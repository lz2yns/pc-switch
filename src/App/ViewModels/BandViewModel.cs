using PcSwitch.App.Mvvm;
using PcSwitch.Core;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

public enum LinkState
{
    None,

    /// <summary>L'autre PC n'est pas encore associé.</summary>
    Waiting,
    Connected,
    Lost,
    Done,
}

/// <summary>Le bandeau des deux PC : devant lequel on se trouve, et si la liaison tient.</summary>
public sealed class BandViewModel : ObservableObject
{
    private PcRole? _role;
    private string _here = "", _other = "";
    private LinkState _state;
    private LinkKind _kind;
    private double _fraction;
    private bool _isLarge, _isMoving;
    private string? _customText;

    public PcRole? Role
    {
        get => _role;
        private set
        {
            if (Set(ref _role, value)) Raise(nameof(IsOldHere), nameof(IsNewHere), nameof(OldName), nameof(NewName));
        }
    }

    public bool IsOldHere => Role == PcRole.Old;
    public bool IsNewHere => Role == PcRole.New;

    /// <summary>Nom Windows de l'ancien PC, vide tant qu'il n'est pas connu.</summary>
    public string OldName => IsOldHere ? _here : _other;
    public string NewName => IsNewHere ? _here : _other;

    public LinkState State
    {
        get => _state;
        private set
        {
            if (Set(ref _state, value)) Raise(nameof(LinkText));
        }
    }

    public LinkKind Kind
    {
        get => _kind;
        private set
        {
            if (Set(ref _kind, value)) Raise(nameof(LinkText));
        }
    }

    public string LinkText => _customText ?? State switch
    {
        LinkState.Waiting => IsOldHere ? "Recherche du nouveau PC…" : "En attente de l'ancien PC…",
        LinkState.Lost => "Liaison coupée, nouvel essai…",
        LinkState.Done => "Transfert terminé",
        LinkState.Connected => Kind switch
        {
            LinkKind.Ethernet => "Reliés par câble",
            LinkKind.WiFi => "Reliés en Wi-Fi",
            _ => "Reliés",
        },
        _ => "",
    };

    /// <summary>Part accomplie, de 0 à 1.</summary>
    public double Fraction
    {
        get => _fraction;
        set
        {
            if (Set(ref _fraction, value)) Raise(nameof(PercentText));
        }
    }

    public string PercentText => Fr.Percent(Fraction);

    /// <summary>Des fichiers circulent en ce moment.</summary>
    public bool IsMoving
    {
        get => _isMoving;
        set => Set(ref _isMoving, value);
    }

    public bool IsLarge
    {
        get => _isLarge;
        set => Set(ref _isLarge, value);
    }

    public void Begin(PcRole role, string here, string? other)
    {
        _here = here;
        _other = other ?? "";
        _customText = null;
        Role = role;
        State = LinkState.Waiting;
        Kind = LinkKind.Unknown;
        Fraction = 0;
        IsMoving = false;
        RaiseAll();
    }

    public void Update(LinkState state, LinkKind kind, string? other)
    {
        if (!string.IsNullOrEmpty(other) && other != _other)
        {
            _other = other;
            Raise(nameof(OldName), nameof(NewName));
        }
        _customText = null;
        Kind = kind;
        State = state;
        Raise(nameof(LinkText));
    }

    /// <summary>Remplace le texte de liaison (association en cours, par exemple).</summary>
    public void Say(string text)
    {
        if (_customText == text) return;
        _customText = text;
        Raise(nameof(LinkText));
    }

    public void Clear()
    {
        _here = _other = "";
        _customText = null;
        Role = null;
        State = LinkState.None;
        Fraction = 0;
        IsMoving = false;
        RaiseAll();
    }
}
