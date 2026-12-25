using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using PcSwitch.Core;
using PcSwitch.Core.Scan;

namespace PcSwitch.App.Services;

/// <summary>L'endroit d'où PC Switch a été ouvert.</summary>
public enum ProgramPlace { ThisPc, Removable, Network }

/// <summary>
/// PC Switch a été ouvert depuis une clé USB ou un dossier du réseau : si elle est retirée pendant le transfert, le programme s'arrête.
/// On propose donc de le poser d'abord sur ce PC.
/// </summary>
public interface IRelocation
{
    ProgramPlace Place { get; }

    /// <summary>Copie le programme sur le Bureau et vérifie la copie. Elle s'ouvrira quand celui-ci se fermera.</summary>
    Task CopyAsync();
}

/// <param name="findDesktop">Où poser la copie.</param>
public sealed class Relocation(string executable, ProgramPlace place, Func<string> findDesktop) : IRelocation, IDisposable
{
    /// <summary>Donné à la copie, pour qu'elle annonce que la clé peut être retirée.</summary>
    public const string CopyArgument = "--copie";

    private const string Name = "PC Switch";

    private volatile bool _abandoned;
    private Task _copying = Task.CompletedTask;

    public ProgramPlace Place { get; } = place;

    /// <summary>La copie qui prendra la suite, une fois prête.</summary>
    public string? Copy { get; private set; }

    public static ProgramPlace PlaceOf(string executable)
    {
        string root = Path.GetPathRoot(executable) ?? "";
        if (root.StartsWith(@"\\", StringComparison.Ordinal)) return ProgramPlace.Network;
        if (root.Equals(Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)) return ProgramPlace.ThisPc;
        try
        {
            return new DriveInfo(root).DriveType switch
            {
                DriveType.Network => ProgramPlace.Network,
                DriveType.Removable or DriveType.CDRom => ProgramPlace.Removable,
                _ => UsbDisks.IsUsb(root) ? ProgramPlace.Removable : ProgramPlace.ThisPc,
            };
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Write("Emplacement de PC Switch", e);
            return ProgramPlace.ThisPc;
        }
    }

    public Task CopyAsync() => _copying = Task.Run(() => Copy = CopyTo(findDesktop()));

    private string CopyTo(string folder)
    {
        byte[] wanted = Fingerprint(executable);
        string target = "";
        for (int i = 1; i == 1 || Path.Exists(target); i++)
        {
            target = Path.Combine(folder, i == 1 ? Name + ".exe" : $"{Name} ({i}).exe");
            // Déjà posé une première fois : rien à refaire. Un autre fichier du même nom n'est jamais remplacé.
            if (File.Exists(target) && Fingerprint(target).AsSpan().SequenceEqual(wanted)) return target;
        }

        string partial = Path.Combine(folder, $"pcswitch-{Guid.NewGuid():N}.partial");
        try
        {
            File.Copy(executable, partial);
            if (!Fingerprint(partial).AsSpan().SequenceEqual(wanted)) throw new IOException("La copie de PC Switch est différente de l'original.");
            if (_abandoned) throw new OperationCanceledException();
            File.Move(partial, target);
            return target;
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    private static byte[] Fingerprint(string file)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream);
    }

    /// <summary>Fenêtre fermée pendant la copie : ne rien laisser de commencé sur le Bureau.</summary>
    public void Dispose()
    {
        if (Copy is not null) return;
        _abandoned = true;
        try
        {
            _copying.Wait();
        }
        catch (AggregateException)
        {
            // L'échec a déjà été montré à l'écran, ou la copie a été abandonnée.
        }
    }

    /// <summary>Ouvre la copie à la place de ce programme, qui se termine.</summary>
    public static void Open(string copy, IEnumerable<string> arguments)
    {
        try
        {
            // Dossier de travail sur ce PC : sinon Windows refuserait d'éjecter la clé.
            using var process = Process.Start(new ProcessStartInfo(copy, arguments.Append(CopyArgument)) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(copy) });
        }
        catch (Exception e) when (e is Win32Exception or IOException)
        {
            Log.Write("Ouverture de la copie", e);
            System.Windows.MessageBox.Show("PC Switch est maintenant sur votre Bureau, mais Windows n'a pas voulu l'ouvrir tout seul.\n\nCliquez deux fois dessus pour continuer.", Name);
        }
    }
}
