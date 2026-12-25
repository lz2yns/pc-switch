using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PcSwitch.Core.Software;

/// <summary>Ce qu'a répondu une commande.</summary>
public sealed record CommandResult(int Code, string Output);

/// <summary>Lance un programme de Windows, sans fenêtre. Remplacé pendant les essais.</summary>
public interface ICommandRunner
{
    /// <summary>Commande de lecture : rend ce qu'elle écrit. Trop longue ou annulée, elle est arrêtée.</summary>
    Task<CommandResult> ReadAsync(string program, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken ct);

    /// <summary>Commande qui agit : rend son code. Annuler arrête seulement l'attente, jamais la commande.</summary>
    Task<int> WaitAsync(string program, IReadOnlyList<string> arguments, CancellationToken ct);
}

public sealed class ProcessRunner : ICommandRunner
{
    private static ProcessStartInfo Prepare(string program, IReadOnlyList<string> arguments)
    {
        // Les arguments sont transmis un par un : aucun interprète de commandes, donc rien à échapper.
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    public async Task<CommandResult> ReadAsync(string program, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken ct)
    {
        var start = Prepare(program, arguments);
        start.RedirectStandardOutput = start.RedirectStandardError = start.RedirectStandardInput = true;
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(start) ?? throw new IOException("Commande non lancée : " + program);
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string text = await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return new CommandResult(process.ExitCode, text);
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Commande trop longue : " + program);
        }
    }

    public async Task<int> WaitAsync(string program, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        // Rien n'est lu : un logiciel qui s'ouvre à la fin de son installation garderait la lecture bloquée.
        using var process = Process.Start(Prepare(program, arguments)) ?? throw new IOException("Commande non lancée : " + program);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            Log.Write("Arrêt d'une commande", e);
        }
    }
}

/// <summary>Ce PC est-il relié à Internet ? La réponse vient de Windows : PC Switch ne contacte personne pour le savoir.</summary>
public static class Internet
{
    private static readonly Guid NetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");

    public static bool IsConnected()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(NetworkListManager);
            if (type is null || Activator.CreateInstance(type) is not { } manager) return true;
            try
            {
                return (bool)((dynamic)manager).IsConnectedToInternet;
            }
            finally
            {
                Marshal.FinalReleaseComObject(manager);
            }
        }
        catch (Exception e)
        {
            // Dans le doute on laisse essayer : l'échec, s'il y en a un, sera expliqué logiciel par logiciel.
            Log.Write("État d'Internet", e);
            return true;
        }
    }
}
