using System.Runtime.InteropServices;

namespace PcSwitch.Core.IO;

/// <summary>Erreur Windows avec son code d'origine.</summary>
public sealed class WindowsIoException : IOException
{
    public WindowsIoException(int code, string operation, string? path = null)
        : base($"{operation} : {Marshal.GetPInvokeErrorMessage(code)} (code {code}){(path is null ? "" : " — " + LongPath.Strip(path))}", unchecked((int)0x80070000) | code)
    {
        Code = code;
    }

    public int Code { get; }
}

public static class IoErrors
{
    public const int FileNotFound = 2;
    public const int PathNotFound = 3;
    public const int AccessDenied = 5;
    public const int NotReady = 21;
    public const int Crc = 23;
    public const int SharingViolation = 32;
    public const int LockViolation = 33;
    public const int HandleDiskFull = 39;
    public const int NotSupported = 50;
    public const int FileExists = 80;
    public const int DiskFull = 112;
    public const int InvalidName = 123;
    public const int AlreadyExists = 183;
    public const int VirusInfected = 225;
    public const int VirusDeleted = 226;
    public const int NoMoreFiles = 18;
    public const int DiskQuotaExceeded = 1295;

    /// <summary>Code Windows porté par une exception d'entrée-sortie (0 si inconnu).</summary>
    public static int CodeOf(Exception error) => error switch
    {
        WindowsIoException w => w.Code,
        FileNotFoundException => FileNotFound,
        DirectoryNotFoundException => PathNotFound,
        UnauthorizedAccessException => AccessDenied,
        IOException when (uint)error.HResult >> 16 == 0x8007 => error.HResult & 0xFFFF,
        _ => 0,
    };

    public static bool IsDiskFull(Exception error) => CodeOf(error) is DiskFull or HandleDiskFull or DiskQuotaExceeded;

    /// <summary>Le disque lui-même a disparu (clé débranchée, disque en panne…).</summary>
    public static bool IsVolumeLost(int code) => code is NotReady or 433 or 1006 or 1110 or 1112 or 1167;

    public static bool IsCloudError(int code) => code is >= 358 and <= 404;

    /// <summary>Traduit une erreur de lecture sur l'ancien PC en raison compréhensible.</summary>
    public static Reason ReadReason(int code) => code switch
    {
        SharingViolation or LockViolation => Reason.Locked,
        AccessDenied => Reason.AccessDenied,
        FileNotFound or PathNotFound => Reason.Vanished,
        VirusInfected or VirusDeleted => Reason.BlockedByAntivirus,
        InvalidName => Reason.UnsafePath,
        _ when IsCloudError(code) => Reason.OnlineOnly,
        _ => Reason.ReadError,
    };
}
