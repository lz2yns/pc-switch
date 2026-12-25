using System.Globalization;

namespace PcSwitch.Core;

/// <summary>Petit journal technique, gardé uniquement sur ce PC. Sert à comprendre une panne.</summary>
public static class Log
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly Lock Gate = new();
    private static string? _file;

    public static void Open(string file)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            _file = file;
        }
    }

    public static void Write(string message)
    {
        lock (Gate)
        {
            if (_file is null) return;
            try
            {
                var info = new FileInfo(_file);
                if (info.Exists && info.Length > MaxBytes) File.Move(_file, _file + ".ancien", overwrite: true);
                File.AppendAllText(_file, $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}  {message}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Un disque plein ne doit pas faire tomber l'application à cause de son propre journal.
            }
        }
    }

    public static void Write(string context, Exception error) => Write($"{context} : {error.GetType().Name} : {error.Message}");
}
