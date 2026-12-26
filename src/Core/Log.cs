using System.Globalization;

namespace PcSwitch.Core;

/// <summary>Petit journal technique, gardé uniquement sur ce PC. Sert à comprendre une panne.</summary>
public static class Log
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, (long Since, int More)> Repeated = [];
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

    /// <summary>Pour un essai refait sans arrêt : la même ligne n'est écrite qu'une fois par minute, pour ne pas noyer le reste.</summary>
    public static void WriteRepeated(string context, Exception error)
    {
        string message = $"{context} : {error.GetType().Name} : {error.Message}";
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (Repeated.TryGetValue(message, out var last) && now - last.Since < 60_000)
            {
                Repeated[message] = last with { More = last.More + 1 };
                return;
            }
            if (Repeated.Count > 100) Repeated.Clear();
            Repeated[message] = (now, 0);
            Write(last.More > 0 ? $"{message} (et {last.More} fois depuis la dernière ligne)" : message);
        }
    }

    public static void Write(string context, Exception error) => Write($"{context} : {error.GetType().Name} : {error.Message}");
}
