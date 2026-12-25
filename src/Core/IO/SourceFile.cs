using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PcSwitch.Core.IO;

/// <summary>Photographie d'un fichier ouvert : sert à détecter qu'il a changé pendant la lecture.</summary>
public readonly record struct FileStamp(long Size, long CreationTime, long LastWriteTime, long ChangeTime, uint Attributes)
{
    public bool SameContentAs(in FileStamp other) => Size == other.Size && LastWriteTime == other.LastWriteTime;
}

/// <summary>
/// Accès aux fichiers de l'ancien PC. Toutes les ouvertures demandent uniquement le droit de LECTURE :
/// aucune fonction de cette classe ne peut modifier, déplacer ou supprimer quoi que ce soit.
/// </summary>
public static unsafe class SourceFile
{
    /// <summary>Ouvre en lecture sans gêner les autres programmes. Rend null et le code d'erreur en cas d'échec.</summary>
    public static SafeFileHandle? OpenShared(string path, out int error) =>
        Open(path, NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, out error);

    /// <summary>
    /// Ouvre en lecture en refusant qu'un autre programme écrive en même temps.
    /// Échoue avec « violation de partage » si un programme a déjà le fichier ouvert en écriture.
    /// </summary>
    public static SafeFileHandle? OpenStable(string path, out int error) =>
        Open(path, NativeMethods.ShareRead | NativeMethods.ShareDelete, out error);

    private static SafeFileHandle? Open(string path, uint share, out int error)
    {
        // OpenNoRecall : ne jamais faire télécharger un fichier « en ligne uniquement ».
        var handle = NativeMethods.CreateFile(LongPath.Extend(path), NativeMethods.GenericRead, share, IntPtr.Zero,
            NativeMethods.OpenExisting, NativeMethods.FlagSequentialScan | NativeMethods.FlagOpenNoRecall, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            error = 0;
            return handle;
        }
        error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        return null;
    }

    public static bool TryStamp(SafeFileHandle handle, out FileStamp stamp, out int error)
    {
        NativeMethods.FileBasicInfo basic;
        NativeMethods.FileStandardInfo standard;
        if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileBasicInfoClass, &basic, (uint)sizeof(NativeMethods.FileBasicInfo))
            || !NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileStandardInfoClass, &standard, (uint)sizeof(NativeMethods.FileStandardInfo)))
        {
            error = Marshal.GetLastPInvokeError();
            stamp = default;
            return false;
        }
        error = 0;
        stamp = new FileStamp(standard.EndOfFile, basic.CreationTime, basic.LastWriteTime, basic.ChangeTime, basic.FileAttributes);
        return true;
    }
}
