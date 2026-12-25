using System.ComponentModel;
using PcSwitch.Core;
using PcSwitch.Network;

namespace PcSwitch.App.Services;

/// <summary>Le vrai pare-feu de Windows.</summary>
public sealed class WindowsFirewallGate : IFirewallGate
{
    private readonly WindowsFirewallRules _rules = CreateRules();
    private FirewallHelper.Session? _session;

    /// <summary>Les autorisations sont limitées à ce programme, à ses ports et au réseau local.</summary>
    public static WindowsFirewallRules CreateRules() => new(Environment.ProcessPath!, NewPcListener.FirewallPorts(WindowsNetworkView.DefaultTcpPort),
        WindowsNetworkView.DefaultUdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public FirewallStatus Check() => _rules.Check();
    public bool IsOpenedByUs => _session is not null || _rules.HasLeftover();

    public async Task<bool> OpenAsync()
    {
        if (_session is not null) return true;
        try
        {
            _session = await FirewallHelper.Session.OpenAsync();
        }
        catch (Exception e) when (e is System.IO.IOException or OperationCanceledException or Win32Exception)
        {
            Log.Write("Ouverture du passage", e);
        }
        return _session is not null;
    }

    public void KeepIfInterrupted(bool keep)
    {
        if (_session is { } session) session.KeepIfInterrupted = keep;
    }

    public async Task<bool> CloseAsync()
    {
        if (_session is { } session)
        {
            _session = null;
            bool closed = await session.RemoveAsync();
            session.Dispose();
            if (closed) return true;
        }
        return !_rules.HasLeftover();
    }

    public async Task<bool> CloseLeftoverAsync()
    {
        try
        {
            await FirewallHelper.RemoveLeftoverAsync();
        }
        catch (Exception e) when (e is System.IO.IOException or Win32Exception)
        {
            Log.Write("Fermeture du passage", e);
        }
        return !_rules.HasLeftover();
    }
}

/// <summary>Essais sur une seule machine : rien ne sort de ce PC, aucun passage à ouvrir.</summary>
public sealed class NoFirewall : IFirewallGate
{
    public FirewallStatus Check() => FirewallStatus.Open;
    public Task<bool> OpenAsync() => Task.FromResult(true);
    public void KeepIfInterrupted(bool keep) { }
    public bool IsOpenedByUs => false;
    public Task<bool> CloseAsync() => Task.FromResult(true);
    public Task<bool> CloseLeftoverAsync() => Task.FromResult(true);
}
