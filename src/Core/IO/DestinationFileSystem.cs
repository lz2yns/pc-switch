using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PcSwitch.Core.IO;

/// <summary>Ce que l'on trouve à un emplacement du nouveau PC.</summary>
public readonly record struct PathInfo(bool Exists, bool IsDirectory, bool IsLink, long Size, long LastWriteTime, uint Attributes, int Error)
{
    public bool IsPlainDirectory => Exists && IsDirectory && !IsLink;
    public bool IsPlainFile => Exists && !IsDirectory && !IsLink;
}

/// <summary>
/// Écritures sur le nouveau PC. Aucune méthode ne peut écraser un fichier existant : on n'écrit que dans
/// des fichiers « .partial » nommés par PC Switch, et le renommage échoue si le nom est déjà pris.
/// Les méthodes sont virtuelles pour que les tests simulent les pannes (disque plein, écriture corrompue…).
/// </summary>
public unsafe class DestinationFileSystem
{
    /// <summary>Crée (ou recommence) un fichier partiel de PC Switch.</summary>
    public virtual SafeFileHandle CreatePartial(string path)
    {
        RequirePartialName(path);
        return Open(path, NativeMethods.CreateAlways);
    }

    /// <summary>Rouvre un fichier partiel laissé par une session précédente ; null s'il n'existe plus.</summary>
    public virtual SafeFileHandle? OpenPartial(string path)
    {
        RequirePartialName(path);
        return Probe(path).IsPlainFile ? Open(path, NativeMethods.OpenExisting) : null;
    }

    private static SafeFileHandle Open(string path, uint disposition)
    {
        var handle = NativeMethods.CreateFile(LongPath.Extend(path), NativeMethods.GenericRead | NativeMethods.GenericWrite,
            NativeMethods.ShareRead, IntPtr.Zero, disposition, NativeMethods.FlagSequentialScan, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new WindowsIoException(error, "Création du fichier", path);
    }

    /// <summary>Réserve la place nécessaire : un disque trop plein est détecté tout de suite.</summary>
    public virtual void Reserve(SafeFileHandle handle, long size)
    {
        long allocation = size;
        if (!NativeMethods.SetFileInformationByHandle(handle, NativeMethods.FileAllocationInfoClass, &allocation, sizeof(long)))
        {
            int error = Marshal.GetLastPInvokeError();
            // Certains systèmes de fichiers ne savent pas réserver : ce n'est pas bloquant.
            if (error is IoErrors.DiskFull or IoErrors.HandleDiskFull) throw new WindowsIoException(error, "Réservation de l'espace");
        }
    }

    public virtual long GetLength(SafeFileHandle handle) => RandomAccess.GetLength(handle);

    public virtual void SetLength(SafeFileHandle handle, long length) => RandomAccess.SetLength(handle, length);

    public virtual void Write(SafeFileHandle handle, ReadOnlySpan<byte> data, long offset) => RandomAccess.Write(handle, data, offset);

    public virtual int Read(SafeFileHandle handle, Span<byte> buffer, long offset) => RandomAccess.Read(handle, buffer, offset);

    /// <summary>Force l'écriture physique sur le disque.</summary>
    public virtual void Flush(SafeFileHandle handle) => RandomAccess.FlushToDisk(handle);

    /// <summary>Applique dates et attributs d'origine (les dates sont au format brut de Windows).</summary>
    public virtual void SetMetadata(SafeFileHandle handle, long creationTime, long lastWriteTime, uint attributes)
    {
        uint kept = attributes & FileAttributesEx.Preserved;
        var info = new NativeMethods.FileBasicInfo
        {
            CreationTime = Math.Max(0, creationTime),
            LastWriteTime = Math.Max(0, lastWriteTime),
            FileAttributes = kept == 0 ? NativeMethods.AttributeNormal : kept,
        };
        if (!NativeMethods.SetFileInformationByHandle(handle, NativeMethods.FileBasicInfoClass, &info, (uint)sizeof(NativeMethods.FileBasicInfo)))
            throw new WindowsIoException(Marshal.GetLastPInvokeError(), "Réglage des dates");
    }

    /// <summary>
    /// Donne son nom définitif au fichier. N'écrase jamais : rend le code d'erreur si le nom est pris.
    /// </summary>
    /// <param name="takeBack">Sens inverse : une copie de PC Switch reconnue abîmée redevient un fichier partiel.</param>
    public virtual int Rename(string from, string to, bool takeBack = false)
    {
        RequirePartialName(takeBack ? to : from);
        // Drapeaux à 0 : ni remplacement, ni copie vers un autre disque.
        return NativeMethods.MoveFileEx(LongPath.Extend(from), LongPath.Extend(to), 0) ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>Supprime un fichier partiel de PC Switch (et seulement cela).</summary>
    public virtual void DeletePartial(string path)
    {
        RequirePartialName(path);
        string extended = LongPath.Extend(path);
        var info = Probe(path);
        if (!info.IsPlainFile) return;
        if ((info.Attributes & NativeMethods.AttributeReadOnly) != 0) File.SetAttributes(extended, FileAttributes.Normal);
        File.Delete(extended);
    }

    public virtual PathInfo Probe(string path)
    {
        if (!NativeMethods.GetFileAttributesEx(LongPath.Extend(path), 0, out var data))
        {
            int error = Marshal.GetLastPInvokeError();
            bool missing = error is IoErrors.FileNotFound or IoErrors.PathNotFound;
            // Doute (accès refusé…) = on considère que quelque chose existe, pour ne rien risquer.
            return new PathInfo(!missing, false, false, -1, 0, 0, error);
        }
        bool directory = (data.FileAttributes & NativeMethods.AttributeDirectory) != 0;
        bool link = (data.FileAttributes & NativeMethods.AttributeReparsePoint) != 0
                    && FileAttributesEx.IsLink(data.FileAttributes, DirectoryLister.ReparseTagOf(path));
        long size = ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
        return new PathInfo(true, directory, link, size, data.LastWriteTime, data.FileAttributes, 0);
    }

    public virtual void CreateDirectory(string path) => Directory.CreateDirectory(LongPath.Extend(path));

    /// <summary>Applique dates et attribut « caché » à un dossier créé par PC Switch.</summary>
    public virtual void SetDirectoryMetadata(string path, long creationTime, long lastWriteTime, uint attributes)
    {
        using var handle = NativeMethods.CreateFile(LongPath.Extend(path), NativeMethods.WriteAttributesAccess,
            NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, IntPtr.Zero,
            NativeMethods.OpenExisting, NativeMethods.FlagBackupSemantics | NativeMethods.FlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw new WindowsIoException(Marshal.GetLastPInvokeError(), "Réglage du dossier", path);
        var info = new NativeMethods.FileBasicInfo
        {
            CreationTime = Math.Max(0, creationTime),
            LastWriteTime = Math.Max(0, lastWriteTime),
            FileAttributes = NativeMethods.AttributeDirectory | (attributes & NativeMethods.AttributeHidden),
        };
        if (!NativeMethods.SetFileInformationByHandle(handle, NativeMethods.FileBasicInfoClass, &info, (uint)sizeof(NativeMethods.FileBasicInfo)))
            throw new WindowsIoException(Marshal.GetLastPInvokeError(), "Réglage du dossier", path);
    }

    public virtual long GetFreeBytes(string path) => DiskSpace.FreeBytes(path);

    private static void RequirePartialName(string path)
    {
        if (!PartialNames.IsPartial(LongPath.NameOf(path)))
            throw new InvalidOperationException("Refus d'écrire en dehors d'un fichier partiel de PC Switch : " + path);
    }
}

/// <summary>
/// Noms des fichiers en cours de copie. Le nom est court et propre à la session : il ne dépasse jamais
/// la limite de 255 caractères et ne peut pas être confondu avec un fichier de l'utilisateur.
/// </summary>
public static class PartialNames
{
    private const string Start = "pcswitch-";
    private const string End = ".partial";

    public static string For(string sessionTag, long fileId) => $"{Start}{sessionTag}-{fileId:x}{End}";

    public static bool IsPartial(string name) =>
        name.StartsWith(Start, StringComparison.OrdinalIgnoreCase) && name.EndsWith(End, StringComparison.OrdinalIgnoreCase);

    public static bool BelongsTo(string name, string sessionTag) =>
        IsPartial(name) && name.StartsWith($"{Start}{sessionTag}-", StringComparison.OrdinalIgnoreCase);
}

public static class DiskSpace
{
    /// <summary>Octets libres pour l'utilisateur sur le disque contenant ce chemin.</summary>
    public static long FreeBytes(string path)
    {
        string existing = ExistingParent(path);
        if (!NativeMethods.GetDiskFreeSpaceEx(LongPath.Extend(existing).TrimEnd('\\') + "\\", out ulong free, out _, out _))
            throw new WindowsIoException(Marshal.GetLastPInvokeError(), "Lecture de l'espace libre", path);
        return (long)Math.Min(free, long.MaxValue);
    }

    public static long TotalBytes(string path)
    {
        string existing = ExistingParent(path);
        if (!NativeMethods.GetDiskFreeSpaceEx(LongPath.Extend(existing).TrimEnd('\\') + "\\", out _, out ulong total, out _))
            throw new WindowsIoException(Marshal.GetLastPInvokeError(), "Lecture de la taille du disque", path);
        return (long)Math.Min(total, long.MaxValue);
    }

    private static string ExistingParent(string path)
    {
        string current = LongPath.Normalize(path);
        while (!Directory.Exists(LongPath.Extend(current)))
        {
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)) break;
            current = parent;
        }
        return current;
    }
}
