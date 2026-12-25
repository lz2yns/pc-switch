using System.Security.Cryptography;

namespace PcSwitch.Network;

public enum PairingRefusal
{
    None = 0,

    /// <summary>Un autre essai est en cours.</summary>
    Busy = 1,

    /// <summary>Trop d'erreurs : attendre un peu.</summary>
    TooManyFailures = 2,
}

/// <summary>
/// Le code à 6 chiffres affiché par le nouveau PC : valable 5 minutes, remplacé après 3 échecs, un seul essai à la fois.
/// Après chaque série d'échecs, l'attente double, pour qu'un programme ne puisse pas essayer des codes à la chaîne.
/// </summary>
public sealed class PairingDesk(TimeProvider? time = null)
{
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(5);
    public const int MaxFailures = 3;

    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private string _code = NewCode();
    private DateTimeOffset _expires = (time ?? TimeProvider.System).GetUtcNow() + Validity;
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;
    private int _failures, _series;
    private bool _busy;

    /// <summary>Le code affiché a changé.</summary>
    public event Action? CodeChanged;

    public string Code
    {
        get
        {
            RenewIfExpired();
            lock (_gate) return _code;
        }
    }

    public TimeSpan TimeLeft
    {
        get
        {
            RenewIfExpired();
            lock (_gate) return _expires - _time.GetUtcNow();
        }
    }

    private static string NewCode() => RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Remplace le code s'il a expiré. À appeler régulièrement par l'interface.</summary>
    public void RenewIfExpired()
    {
        lock (_gate)
        {
            // Pendant un essai, le code reste celui que l'utilisateur vient de lire.
            if (_busy || _time.GetUtcNow() < _expires) return;
            Renew();
        }
        CodeChanged?.Invoke();
    }

    private void Renew()
    {
        string previous = _code;
        do _code = NewCode(); while (_code == previous);
        _expires = _time.GetUtcNow() + Validity;
        _failures = 0;
    }

    /// <summary>Réserve un essai. En cas de succès, <see cref="End"/> doit être appelé ensuite, quoi qu'il arrive.</summary>
    internal PairingRefusal TryBegin(out string code, out TimeSpan wait)
    {
        RenewIfExpired();
        lock (_gate)
        {
            code = "";
            wait = _blockedUntil - _time.GetUtcNow();
            if (wait > TimeSpan.Zero) return PairingRefusal.TooManyFailures;
            wait = TimeSpan.Zero;
            if (_busy) return PairingRefusal.Busy;
            _busy = true;
            code = _code;
            return PairingRefusal.None;
        }
    }

    /// <summary>Fin d'un essai. Tout ce qui n'est pas une réussite compte comme un échec, y compris un abandon en cours de route.</summary>
    internal void End(bool success)
    {
        bool renewed = false;
        lock (_gate)
        {
            _busy = false;
            if (success)
            {
                // Un code ne sert qu'une fois.
                Renew();
                _series = 0;
                renewed = true;
            }
            else if (++_failures >= MaxFailures)
            {
                Renew();
                var wait = TimeSpan.FromSeconds(5 * Math.Pow(2, Math.Min(_series++, 10)));
                _blockedUntil = _time.GetUtcNow() + (wait < MaxWait ? wait : MaxWait);
                renewed = true;
            }
        }
        if (renewed) CodeChanged?.Invoke();
    }
}
