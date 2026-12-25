using System.Diagnostics;
using System.Globalization;
using System.Net;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Scan;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.TestHost;

/// <summary>
/// L'ancien et le nouveau PC, chacun dans son propre programme et sans écran : mêmes réglages que l'application,
/// mais des dossiers à part et le réseau interne de ce PC. Peuvent être tués et relancés à tout moment.
/// </summary>
internal static class TwoPcsCommands
{
    private static void Print(string text) => Console.WriteLine(text);

    private static string Describe(TransferPhase phase, TransferSnapshot s) => string.Create(CultureInfo.InvariantCulture,
        $"PROGRES {s.Fraction * 100:F1} {phase} {s.DoneFiles}/{s.Files} {s.BytesPerSecond / 1048576:F0}Mo/s flux={s.Lanes} reste={s.SecondsLeft:F0}s");

    private static string Memory() => $"memoire_max_Mo={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}";

    /// <summary>nouveau &lt;profil&gt; &lt;travail&gt; &lt;port&gt; : attend l'ancien PC, accepte tout seul, reçoit, puis s'arrête quand l'ancien PC a dit au revoir.</summary>
    public static int New(string profile, string work, int port)
    {
        var files = new SessionFiles(work);
        Log.Open(files.TechnicalLog);
        var planner = new DestinationPlanner(new FolderSetUnder(profile));
        using var goodbye = new ManualResetEventSlim();
        using var host = new NewPcHost(new LoopbackNetworkView(port, 0), files, "PC-NEUF", saved =>
        {
            var session = new NewPcSession(saved, files, planner, new TransferOptions(), new SessionTimings(), _ => new NewPcHello("PC-NEUF", LinkKind.Loopback, 0, false, saved.NewPcId,
                [.. planner.ReadDrives().Select(d => new DriveSpace(d.Root, d.Label, d.Free, d.Total))], [], default));
            session.PeerFinished += _ => goodbye.Set();
            return session;
        });
        if (host.Port != port) throw new InvalidOperationException($"Le port {port} est pris.");
        host.PairingRequested += request => Task.Run(() => host.Accept(request));
        host.Start();
        Print("CODE " + host.Desk.Code);
        while (!goodbye.Wait(50))
            if (host.Session is { } session) Print(Describe(session.Phase, session.Progress));

        var t = host.Session!.Journal!.ReadTotals();
        Print($"FIN copies={t.CopiedFiles} identiques={t.IdenticalFiles} erreurs={t.FailedFiles} non_copies={t.NotCopiedFiles} total={t.Files} {Memory()}");
        foreach (var failure in host.Session.Journal.ReadFailures().Take(10)) Print($"ERREUR {failure.Reason} {failure.Detail} : {failure.Path[..Math.Min(80, failure.Path.Length)]}");
        host.Session.Finish(completed: true);
        return t.CopiedFiles + t.IdenticalFiles == t.Files ? 0 : 2;
    }

    /// <summary>ancien &lt;source&gt; &lt;travail&gt; &lt;port&gt; &lt;code&gt; : s'associe (ou retrouve son association), envoie tout, dit au revoir.</summary>
    public static int Old(string source, string work, int port, string code)
    {
        var files = new SessionFiles(work);
        Log.Open(files.TechnicalLog);
        var network = new LoopbackNetworkView(0, 0);
        var saved = ProtectedFile.Load<SavedSession>(files.Association);
        if (saved is null)
        {
            var path = new NetworkPath(network.Adapters()[0], IPAddress.Loopback, LinkKind.Loopback, 0);
            saved = OldPcSession.Pair(files, [path], port, Guid.Empty, code, "VIEUX-PC", null, default);
            Print("ASSOCIE");
        }
        else
        {
            Print("RETROUVE");
        }

        using var session = new OldPcSession(saved, files, network, null, new TransferOptions(), new SessionTimings(), _ => new OldPcHello("VIEUX-PC", LinkKind.Loopback, false));
        session.Start();
        if (!session.HasStarted)
        {
            var manifest = SourceManifest.Create(files.Manifest);
            var totals = new SourceScanner(new ExclusionRules(new SystemLocations())).Scan(new ScanRoot { Id = 1, BasePath = source }, manifest);
            manifest.SaveRoot(new SourceRoot { Id = 1, Kind = RootKind.Documents, Label = "Documents", BasePath = source, Selected = true, Totals = totals });
            manifest.Flush();
            session.Begin(manifest, new StartTransfer([new ChosenRoot(1, RootKind.Documents, "Documents", source, totals.Files, totals.Bytes, null)]));
        }
        while (session.Status?.Phase != TransferPhase.Finished)
        {
            if (session.Problem is { } problem)
            {
                Print("REFUS " + problem);
                return 3;
            }
            if (session.Status is { } status) Print(Describe(status.Phase, status.Progress));
            Thread.Sleep(50);
        }
        Print("FIN " + Memory());
        session.Finish(completed: true);
        return 0;
    }
}
