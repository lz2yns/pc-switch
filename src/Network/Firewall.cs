using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using PcSwitch.Core;

namespace PcSwitch.Network;

public enum FirewallStatus
{
    /// <summary>L'autre PC peut déjà se connecter.</summary>
    Open,

    /// <summary>Il faut ajouter une autorisation (demande d'accord de Windows).</summary>
    NeedsRule,

    /// <summary>Windows est réglé pour refuser toute connexion, même autorisée.</summary>
    BlocksEverything,

    /// <summary>Impossible de le savoir (pare-feu d'une autre marque, par exemple).</summary>
    Unknown,
}

/// <summary>Autorisation ouverte dans le pare-feu de Windows, pour cette application et le réseau local seulement.</summary>
public interface IFirewallRules
{
    void Add();
    void Remove();
}

/// <summary>Accès au pare-feu de Windows par son interface officielle. Ajouter ou retirer exige les droits d'administrateur.</summary>
public sealed class WindowsFirewallRules(string executable, string tcpPorts, string udpPort) : IFirewallRules
{
    public const string RuleName = "PC Switch (temporaire)";

    /// <summary>Le réseau local, et les adresses que deux PC se donnent quand un câble les relie directement (elles ne sortent jamais du câble).</summary>
    private const string LocalNetwork = "LocalSubnet,169.254.0.0/255.255.0.0";

    private const int Inbound = 1, Block = 0, Allow = 1, Tcp = 6, Udp = 17, AllProfiles = 0x7FFFFFFF;

    private static dynamic CreateObject(string name) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(name) ?? throw new InvalidOperationException("Pare-feu de Windows absent."))!;

    /// <summary>Consulte l'état du pare-feu, sans rien changer et sans droits particuliers.</summary>
    public FirewallStatus Check()
    {
        try
        {
            dynamic policy = CreateObject("HNetCfg.FwPolicy2");
            int active = policy.CurrentProfileTypes;
            int filtering = 0;
            foreach (int profile in new[] { 1, 2, 4 })
            {
                if ((active & profile) == 0 || !(bool)policy.FirewallEnabled[profile]) continue;
                filtering |= profile;
                if ((bool)policy.BlockAllInboundTraffic[profile]) return FirewallStatus.BlocksEverything;
            }
            if (filtering == 0) return FirewallStatus.Open;

            bool tcp = false, udp = false;
            foreach (dynamic rule in policy.Rules)
            {
                if (!IsOurs(rule) || !(bool)rule.Enabled || (int)rule.Direction != Inbound) continue;
                // Windows crée une interdiction quand on ferme sa fenêtre d'alerte ; elle l'emporte sur toute autorisation.
                if ((int)rule.Action == Block) return FirewallStatus.NeedsRule;
                if (((int)rule.Profiles & filtering) != filtering) continue;
                int protocol = rule.Protocol;
                tcp |= protocol is Tcp or 256;
                udp |= protocol is Udp or 256;
            }
            return tcp && udp ? FirewallStatus.Open : FirewallStatus.NeedsRule;
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException)
        {
            Log.Write("Lecture du pare-feu", e);
            return FirewallStatus.Unknown;
        }
    }

    /// <summary>
    /// Une autorisation ajoutée par PC Switch est-elle encore là, même si le programme a changé de place depuis ?
    /// Simple lecture, sans droits particuliers.
    /// </summary>
    public bool HasLeftover()
    {
        try
        {
            return IsThere(CreateObject("HNetCfg.FwPolicy2"));
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException)
        {
            Log.Write("Lecture du pare-feu", e);
        }
        return false;
    }

    private static bool IsThere(dynamic policy)
    {
        foreach (dynamic rule in policy.Rules)
            if (string.Equals(rule.Name as string, RuleName, StringComparison.Ordinal)) return true;
        return false;
    }

    private bool IsOurs(dynamic rule) => string.Equals(rule.ApplicationName as string, executable, StringComparison.OrdinalIgnoreCase);

    public void Add()
    {
        Remove();
        dynamic policy = CreateObject("HNetCfg.FwPolicy2");
        policy.Rules.Add(Describe(Tcp, tcpPorts));
        policy.Rules.Add(Describe(Udp, udpPort));
    }

    /// <summary>L'autorisation, telle qu'elle sera ajoutée.</summary>
    internal dynamic Describe(int protocol, string ports)
    {
        dynamic rule = CreateObject("HNetCfg.FWRule");
        rule.Name = RuleName;
        rule.Description = "Permet à l'ancien PC de se connecter pendant un transfert PC Switch. Retirée automatiquement à la fin.";
        rule.ApplicationName = executable;
        rule.Protocol = protocol;
        rule.LocalPorts = ports;
        rule.RemoteAddresses = LocalNetwork;
        rule.Direction = Inbound;
        rule.Action = Allow;
        rule.Profiles = AllProfiles;
        rule.EdgeTraversal = false;
        rule.Enabled = true;
        return rule;
    }

    /// <summary>
    /// Retire nos autorisations, et les interdictions que Windows a pu créer pour cette application.
    /// Aucune autre règle n'est touchée.
    /// </summary>
    public void Remove()
    {
        dynamic policy = CreateObject("HNetCfg.FwPolicy2");
        // Un appel ne retire qu'une règle de ce nom : on recommence tant qu'il en reste.
        for (int i = 0; i < 50 && (bool)IsThere(policy); i++) policy.Rules.Remove(RuleName);
        // La suppression se fait par nom : on neutralise les règles de Windows sans supprimer par erreur celle d'un autre programme.
        foreach (dynamic rule in policy.Rules)
            if (IsOurs(rule) && (int)rule.Direction == Inbound && (int)rule.Action == Block) rule.Enabled = false;
    }
}

/// <summary>
/// La partie de PC Switch qui tourne avec les droits d'administrateur. Elle ne sait faire qu'une chose : ouvrir puis refermer
/// l'accès du pare-feu, pour son propre fichier .exe. Elle reste en attente pour pouvoir refermer sans redemander l'accord.
/// </summary>
public static class FirewallHelper
{
    public const string Argument = "--pare-feu";
    public const string RemoveArgument = "--pare-feu-retirer";

    private const byte Ready = 1, Failed = 2, Keep = 10, DoNotKeep = 11, Remove = 12;

    /// <summary>Corps du programme lancé avec les droits d'administrateur.</summary>
    public static int Run(string pipeName, IFirewallRules rules)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        pipe.Connect(10_000);
        try
        {
            rules.Add();
            pipe.WriteByte(Ready);
        }
        catch (Exception e)
        {
            Log.Write("Ouverture du pare-feu", e);
            pipe.WriteByte(Failed);
            return 1;
        }

        bool keep = false;
        while (true)
        {
            int command;
            try
            {
                command = pipe.ReadByte();
            }
            catch (IOException)
            {
                command = -1;
            }
            if (command == Keep) keep = true;
            else if (command == DoNotKeep) keep = false;
            else if (command == Remove || !keep)
            {
                rules.Remove();
                if (command == Remove) TryAnswer(pipe);
                return 0;
            }
            else return 0; // Application fermée en plein transfert : l'accès doit resservir à la reprise.
        }
    }

    private static void TryAnswer(Stream pipe)
    {
        try
        {
            pipe.WriteByte(Ready);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Côté application : l'accès ouvert, tant qu'il est nécessaire.</summary>
    public sealed class Session : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private bool _closed;

        private Session(NamedPipeServerStream pipe) => _pipe = pipe;

        /// <summary>
        /// Lance la partie « administrateur » (Windows affiche sa demande d'accord) et attend que l'accès soit ouvert.
        /// Rend null si l'utilisateur refuse.
        /// </summary>
        /// <param name="launch">Lance le programme ; remplacé dans les tests.</param>
        public static async Task<Session?> OpenAsync(Action<string>? launch = null, CancellationToken ct = default)
        {
            string name = "PCSwitch-" + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            try
            {
                (launch ?? (pipeName => LaunchElevated(Argument, pipeName)))(name);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                await pipe.WaitForConnectionAsync(limit.Token).ConfigureAwait(false);
                byte[] answer = new byte[1];
                if (await pipe.ReadAsync(answer, limit.Token).ConfigureAwait(false) == 1 && answer[0] == Ready) return new Session(pipe);
                throw new IOException("Le pare-feu de Windows a refusé la modification.");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == UserRefused)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>Un transfert est en cours : si l'application s'arrête, garder l'accès pour la reprise.</summary>
        public bool KeepIfInterrupted
        {
            set => Send(value ? Keep : DoNotKeep);
        }

        private bool Send(byte command)
        {
            try
            {
                _pipe.WriteByte(command);
                _pipe.Flush();
                return true;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>Referme l'accès. Vrai si c'est confirmé.</summary>
        public async Task<bool> RemoveAsync()
        {
            if (_closed) return true;
            _closed = true;
            if (!Send(Remove)) return false;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                byte[] answer = new byte[1];
                return await _pipe.ReadAsync(answer, limit.Token).ConfigureAwait(false) == 1 && answer[0] == Ready;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                return false;
            }
        }

        /// <summary>Ferme la liaison : la partie « administrateur » referme l'accès elle-même, sauf transfert en cours.</summary>
        public void Dispose() => _pipe.Dispose();
    }

    private const int UserRefused = 1223;

    /// <summary>Referme un accès resté ouvert après un redémarrage. Redemande l'accord de Windows. Faux si refusé.</summary>
    public static async Task<bool> RemoveLeftoverAsync()
    {
        try
        {
            using var process = LaunchElevated(RemoveArgument, "");
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == UserRefused)
        {
            return false;
        }
    }

    private static Process LaunchElevated(string argument, string value) =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{argument} {value}".TrimEnd()) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })
        ?? throw new IOException("Le programme n'a pas pu être lancé.");
}
