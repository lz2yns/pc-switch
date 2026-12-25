using System.Runtime.InteropServices;

namespace PcSwitch.Core.IO;

/// <summary>Un élément d'un dossier, tel que Windows le décrit (dates au format brut FILETIME).</summary>
public readonly record struct DirectoryItem(string Name, uint Attributes, long Size, long CreationTime, long LastWriteTime, uint ReparseTag)
{
    public bool IsDirectory => (Attributes & NativeMethods.AttributeDirectory) != 0;

    /// <summary>
    /// Jonction, lien symbolique, point de montage… : l'élément désigne un autre emplacement.
    /// Les fichiers OneDrive ont aussi un « reparse point », mais ce ne sont pas des liens.
    /// </summary>
    public bool IsLink => FileAttributesEx.IsLink(Attributes, ReparseTag);

    /// <summary>Le contenu n'est pas sur ce PC : le lire déclencherait un téléchargement.</summary>
    public bool IsOnlineOnly => FileAttributesEx.IsOnlineOnly(Attributes);
}

public static class FileAttributesEx
{
    /// <summary>Attributs recopiés sur le nouveau PC : lecture seule, caché, système.</summary>
    public const uint Preserved = NativeMethods.AttributeReadOnly | NativeMethods.AttributeHidden | NativeMethods.AttributeSystem;

    public static bool IsOnlineOnly(uint attributes) =>
        (attributes & (NativeMethods.AttributeRecallOnDataAccess | NativeMethods.AttributeRecallOnOpen | NativeMethods.AttributeOffline)) != 0;

    /// <summary>Bit « name surrogate » : le point d'analyse remplace le nom d'un autre élément.</summary>
    public static bool IsLink(uint attributes, uint reparseTag) =>
        (attributes & NativeMethods.AttributeReparsePoint) != 0 && (reparseTag & 0x20000000) != 0;
}

public static unsafe class DirectoryLister
{
    /// <summary>
    /// Lit un dossier entier dans <paramref name="items"/> et rend le code d'erreur Windows (0 si tout va bien).
    /// En cas d'erreur en cours de route, les éléments déjà lus restent dans la liste.
    /// </summary>
    public static int List(string directory, List<DirectoryItem> items) => List(directory, items, out _);

    /// <param name="self">
    /// Le dossier lui-même (entrée « . »), avec ses dates exactes : celles vues depuis le dossier parent peuvent être en retard.
    /// Null à la racine d'un disque.
    /// </param>
    public static int List(string directory, List<DirectoryItem> items, out DirectoryItem? self)
    {
        self = null;
        items.Clear();
        NativeMethods.FindData data;
        const int basicInfo = 1, largeFetch = 2;
        IntPtr find = NativeMethods.FindFirstFileEx(LongPath.Combine(LongPath.Extend(directory), "*"), basicInfo, &data, 0, IntPtr.Zero, largeFetch);
        if (find == -1)
        {
            int error = Marshal.GetLastPInvokeError();
            return error == IoErrors.FileNotFound ? 0 : error;
        }
        try
        {
            do
            {
                var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(data.FileName);
                if (name is ".") self = ToItem(".", data);
                if (name is "." or "..") continue;
                items.Add(ToItem(name.ToString(), data));
            }
            while (NativeMethods.FindNextFile(find, &data));
            int end = Marshal.GetLastPInvokeError();
            return end == IoErrors.NoMoreFiles ? 0 : end;
        }
        finally
        {
            NativeMethods.FindClose(find);
        }
    }

    /// <summary>Étiquette du point d'analyse d'un élément (0 s'il n'en a pas).</summary>
    public static uint ReparseTagOf(string path)
    {
        NativeMethods.FindData data;
        IntPtr find = NativeMethods.FindFirstFileEx(LongPath.Extend(path), 1, &data, 0, IntPtr.Zero, 0);
        if (find == -1) return 0;
        NativeMethods.FindClose(find);
        return (data.FileAttributes & NativeMethods.AttributeReparsePoint) != 0 ? data.ReparseTag : 0;
    }

    private static DirectoryItem ToItem(string name, in NativeMethods.FindData data)
    {
        uint tag = (data.FileAttributes & NativeMethods.AttributeReparsePoint) != 0 ? data.ReparseTag : 0;
        long size = ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
        return new DirectoryItem(name, data.FileAttributes, size, data.CreationTime, data.LastWriteTime, tag);
    }
}
