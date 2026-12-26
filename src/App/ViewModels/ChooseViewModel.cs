using System.Collections.ObjectModel;
using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.Extras;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Scan;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Un disque du nouveau PC où ranger un élément. <paramref name="Root"/> null = l'emplacement habituel.</summary>
public sealed record DriveChoice(string? Root, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Une ligne à cocher.</summary>
public sealed class ChoiceRow : ObservableObject
{
    private readonly Action _changed;
    private bool _isChecked, _isReady, _isBlocked, _isAlreadyThere;
    private ScanTotals? _totals;
    private IReadOnlyList<DriveChoice> _drives = [];
    private DriveChoice? _drive;

    public ChoiceRow(SourceProposal proposal, bool inCloud, Action changed, Action<ChoiceRow>? remove)
    {
        Proposal = proposal;
        InCloud = inCloud;
        _changed = changed;
        _isChecked = proposal.CheckedByDefault;
        RemoveCommand = remove is null ? null : new RelayCommand(() => remove(this));
    }

    public SourceProposal Proposal { get; private set; }
    public RootKind Kind => Proposal.Kind;
    public string Title => Proposal.Label;
    public override string ToString() => Title;
    public bool InCloud { get; }
    public ICommand? RemoveCommand { get; }

    public bool IsChecked
    {
        get => _isChecked && !_isBlocked;
        set
        {
            if (_isBlocked || !Set(ref _isChecked, value)) return;
            Raise(nameof(CanChooseDrive));
            _changed();
        }
    }

    /// <summary>Ne peut pas être copié pour l'instant (jeu Steam alors que Steam manque sur le nouveau PC). Le choix de l'utilisateur est gardé.</summary>
    public bool IsBlocked
    {
        get => _isBlocked;
        internal set
        {
            if (Set(ref _isBlocked, value)) Raise(nameof(IsChecked), nameof(CanCheck), nameof(CanChooseDrive));
        }
    }

    /// <summary>Jeu déjà installé sur le nouveau PC : décoché, mais l'utilisateur peut y tenir.</summary>
    public bool IsAlreadyThere
    {
        get => _isAlreadyThere;
        internal set
        {
            if (!Set(ref _isAlreadyThere, value)) return;
            _isChecked = !value && Proposal.CheckedByDefault;
            Raise(nameof(IsChecked), nameof(Detail), nameof(CanChooseDrive));
        }
    }

    /// <summary>L'analyse de cet élément est terminée.</summary>
    public bool IsReady => _isReady;

    /// <summary>Rien à copier ni à signaler. Un dossier dont tout est illisible ou en ligne n'est pas vide : le rapport doit le dire.</summary>
    public bool IsEmpty => _isReady && _totals!.IsEmpty;
    public bool CanCheck => !IsEmpty && !_isBlocked;
    public long Files => _totals?.Files ?? 0;
    public long Bytes => _totals?.Bytes ?? 0;

    /// <summary>Coché et utile : c'est ce qui sera copié.</summary>
    public bool IsTaken => IsChecked && !IsEmpty;

    /// <summary>Favoris, fond d'écran ou liste des logiciels : la taille des fichiers n'y dit rien d'utile.</summary>
    private bool IsPrepared => RootKinds.IsPrepared(Kind);

    public string SizeText => _isReady && Files == 0 ? IsEmpty ? "Vide" : "Rien à copier"
        : IsPrepared ? _isReady ? Proposal.Summary ?? "" : ""
        : _totals is null ? "" : Fr.Size(Bytes);

    public string FilesText => _isReady && (Files == 0 || IsPrepared) ? ""
        : IsPrepared ? "Préparation…"
        : _totals is null ? "En attente…" : Fr.Files(Files) + (_isReady ? "" : "…");

    public string? Detail => IsAlreadyThere ? "Déjà présent sur le nouveau PC." : Proposal.Hint switch
    {
        SourceHint.AlsoInCloud => "Déjà dans OneDrive : ces fichiers reviendront en vous y connectant sur le nouveau PC.",
        SourceHint.ExternalDisk => "Disque externe : le plus simple est de le brancher directement sur le nouveau PC.",
        SourceHint.LooksLikeProgram => "Contient un programme : mieux vaut le réinstaller que le copier.",
        _ when Proposal.Kind == RootKind.Folder && Proposal.Include is null => Proposal.Path,
        _ when InCloud => "Rangé dans OneDrive sur cet ancien PC.",
        _ when Kind == RootKind.Software => "Pour les réinstaller ensuite en quelques clics.",
        _ => null,
    };

    /// <summary>Ce qui ne pourra pas être copié, annoncé avant de commencer.</summary>
    public string? Note
    {
        get
        {
            if (_totals is not { } t) return null;
            if (Proposal.Unreadable.Count > 0) return DescribeUnreadable();
            var parts = new List<string>();
            if (t.OnlineOnlyFiles > 0) parts.Add(Fr.Count(t.OnlineOnlyFiles, "fichier n'existe qu'en ligne et ne sera pas copié", "fichiers n'existent qu'en ligne et ne seront pas copiés"));
            if (t.Unreadable > 0) parts.Add(Fr.Count(t.Unreadable, "élément est illisible", "éléments sont illisibles"));
            return parts.Count == 0 ? null : string.Join(". ", parts) + ". Le rapport en donnera la liste.";
        }
    }

    /// <summary>Favoris d'un navigateur qui ne se laisse pas lire : dire lequel, et quoi faire.</summary>
    private string DescribeUnreadable() => string.Join(" ", Proposal.Unreadable.GroupBy(u => u.Reason).Select(group =>
    {
        string names = Fr.List([.. group.Select(u => u.Name)]);
        return group.Key switch
        {
            Reason.Locked => $"{names} : fermez ce navigateur, PC Switch réessaiera tout seul.",
            Reason.BrowserOnly => $"{names} : seul ce navigateur sait les lire. Utilisez sa synchronisation, expliquée plus bas.",
            _ => $"{names} : lecture impossible. Le rapport en gardera la trace.",
        };
    }));

    public IReadOnlyList<DriveChoice> Drives
    {
        get => _drives;
        private set
        {
            if (Set(ref _drives, value)) Raise(nameof(CanChooseDrive));
        }
    }

    /// <summary>Le choix du disque n'a de sens que si le nouveau PC en a plusieurs.</summary>
    public bool CanChooseDrive => Drives.Count > 1 && IsTaken && !IsPrepared;

    public DriveChoice? Drive
    {
        get => _drive;
        set
        {
            if (value is null || !Set(ref _drive, value)) return;
            _changed();
        }
    }

    public string? OtherDrive => Drive?.Root;

    /// <summary>L'élément annoncé est prêt, ou vient d'être refait : ses chiffres sont à recalculer.</summary>
    internal void Replace(SourceProposal proposal)
    {
        Proposal = proposal;
        _totals = null;
        _isReady = false;
        RaiseAll();
    }

    internal void Update(ScanTotals totals, bool done)
    {
        _totals = totals;
        _isReady = done;
        Raise(nameof(IsReady), nameof(IsEmpty), nameof(CanCheck), nameof(SizeText), nameof(FilesText), nameof(Note), nameof(CanChooseDrive));
    }

    internal void OfferDrives(IReadOnlyList<DriveChoice> drives)
    {
        if (drives.SequenceEqual(Drives)) return;
        string? wanted = OtherDrive;
        Drives = drives;
        // Le disque choisi a pu être débranché : retour à l'emplacement habituel.
        _drive = drives.FirstOrDefault(d => d.Root == wanted) ?? drives.FirstOrDefault();
        Raise(nameof(Drive));
    }
}

/// <summary>Un chiffre et ce qu'il veut dire : « 289 Go », « à copier, 122 795 fichiers ».</summary>
public sealed record Fact(string Value, string Text, bool IsBad = false);

/// <summary>Une rubrique de la page : un titre, des lignes à cocher, parfois un message et des boutons.</summary>
public sealed class ChoiceGroup : ObservableObject
{
    /// <summary>En dessous, cocher les lignes une à une va aussi vite.</summary>
    private const int WorthToggling = 5;

    private readonly RelayCommand _toggleAll;
    private string? _message, _toggleAllText;
    private bool _isProblem;

    public ChoiceGroup(string title, ICommand? add = null)
    {
        Title = title;
        AddCommand = add;
        _toggleAll = new RelayCommand(ToggleAll);
    }

    public string Title { get; }
    public override string ToString() => Title;
    public ObservableCollection<ChoiceRow> Rows { get; } = [];
    public ICommand? AddCommand { get; }

    /// <summary>« Tout cocher » ou « Tout décocher ». Null pour une liste courte.</summary>
    public string? ToggleAllText { get => _toggleAllText; private set => Set(ref _toggleAllText, value); }
    public ICommand ToggleAllCommand => _toggleAll;

    public string? Message { get => _message; private set => Set(ref _message, value); }
    public bool IsProblem { get => _isProblem; private set => Set(ref _isProblem, value); }

    internal void Say(string? message, bool isProblem = false) => (IsProblem, Message) = (isProblem, message);

    internal void Refresh()
    {
        var free = Rows.Where(r => r.CanCheck).ToList();
        ToggleAllText = free.Count < WorthToggling ? null : free.Exists(r => r.IsChecked) ? "Tout décocher" : "Tout cocher";
    }

    private void ToggleAll()
    {
        var free = Rows.Where(r => r.CanCheck).ToList();
        bool value = !free.Exists(r => r.IsChecked);
        foreach (var row in free) row.IsChecked = value;
    }
}

/// <summary>Un élément que PC Switch prépare lui-même, et où il en est.</summary>
internal sealed class ExtraWork(ChoiceRow row)
{
    public ChoiceRow Row { get; } = row;
    public PreparedExtra? Ready { get; set; }

    /// <summary>Préparation en cours, jusqu'à ce que la page en ait tenu compte.</summary>
    public Task Running { get; set; } = Task.CompletedTask;

    /// <summary>Sa partie qui écrit sur le disque, en arrière-plan : la seule à attendre quand la page disparaît.</summary>
    public Task Writing { get; set; } = Task.CompletedTask;
}

/// <summary>Écran 3, sur l'ancien PC : analyse, cases à cocher, place et durée.</summary>
public sealed class ChooseViewModel : PageViewModel
{
    /// <summary>Débit habituel d'un câble réseau ordinaire, pour comparer avec le Wi-Fi.</summary>
    private const double CableSpeed = 105_000_000;

    private const string CannotWrite = "PC Switch n'arrive plus à écrire sa liste sur ce PC. Libérez un peu de place (videz la corbeille), puis réessayez.";

    private readonly AppEnvironment _env;
    private readonly OldPcSession _session;
    private readonly IShell _shell;
    private readonly ExtrasBuilder _extras;
    private readonly List<ExtraWork> _works = [];
    private readonly CancellationTokenSource _stopExtras = new();
    private readonly SteamWatch? _steam;
    private readonly SourceCatalog _catalog;
    private readonly SourceManifest _manifest;
    private readonly SourceAnalysis _analysis;
    private readonly AsyncCommand _start;
    private readonly List<(ChoiceRow Row, string Root)> _suggestion = [];
    private bool _isStarting, _isDisposed, _isMeasuring;
    private string? _problem, _missingText, _suggestionText, _cableText, _cloudText, _folderText, _steamText, _cutText, _waitText;
    private readonly CutAdvice _advice;
    private Fact? _total, _space, _duration;
    private double? _speed;
    private NetworkPath? _measuredPath;
    private StartProblem? _explained;

    public ChooseViewModel(AppEnvironment env, OldPcSession session, IShell shell, ICommand stop)
    {
        _env = env;
        _session = session;
        _shell = shell;
        StopCommand = stop;
        var rules = new ExclusionRules(env.Locations, [env.Files.Folder]);
        _catalog = new SourceCatalog(env.Folders, rules, env.SourceDrives) { SystemDrive = env.SystemDrive, Steam = env.Steam.Find() };
        _manifest = SourceManifest.Create(env.Files.Manifest);
        _analysis = new SourceAnalysis(_manifest, rules);
        _analysis.Progressed += (id, totals, done) => env.Ui.Post(() => OnProgress(id, totals, done));
        _analysis.Failed += _ => env.Ui.Post(() => Problem = CannotWrite);

        _start = new AsyncCommand(StartAsync, () => FindObstacle() is null);
        AddFolderCommand = new RelayCommand(AddFolder, () => !IsStarting);
        SuggestCommand = new RelayCommand(ApplySuggestion);
        PasswordsCommand = new RelayCommand(ExplainPasswords);
        RetryCommand = new RelayCommand(() =>
        {
            Problem = null;
            _analysis.Resume();
            foreach (var work in _works.Where(w => w.Ready is null && w.Running.IsCompleted)) Prepare(work);
            Recalculate();
        });

        Groups = [new ChoiceGroup("Vos dossiers"), new ChoiceGroup("Autres disques et dossiers", AddFolderCommand), new ChoiceGroup("Jeux"), new ChoiceGroup("Réglages et logiciels")];
        var proposals = _catalog.Find();
        foreach (var proposal in proposals) AddRow(proposal, null);
        _analysis.Add(proposals);
        if (proposals.Any(p => p.Kind == RootKind.SteamGame)) _steam = Own(new SteamWatch(env, "Fermez-le pour pouvoir copier vos jeux.", Recalculate));

        _extras = env.CreateExtras();
        foreach (var announced in _extras.Announce())
        {
            var work = new ExtraWork(AddRow(_catalog.Adopt(announced), null));
            _works.Add(work);
            Prepare(work);
        }
        Own(env.Ui.Every(RetryExtrasEvery, RetryExtras));
        _advice = new CutAdvice(env.Clock);
        Own(env.Ui.Every(TimeSpan.FromSeconds(1), LookAtLink));
        Refresh();
    }

    /// <summary>Un navigateur ouvert peut retenir ses favoris : on regarde de temps en temps s'il a été fermé.</summary>
    private static readonly TimeSpan RetryExtrasEvery = TimeSpan.FromSeconds(4);

    public IReadOnlyList<ChoiceGroup> Groups { get; }
    public ICommand StartCommand => _start;
    public ICommand StopCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand SuggestCommand { get; }
    public ICommand RetryCommand { get; }

    /// <summary>Explique comment retrouver les mots de passe des navigateurs, qui ne se copient pas.</summary>
    public ICommand PasswordsCommand { get; }

    /// <summary>Steam sur cet ancien PC. Null s'il n'a aucun jeu.</summary>
    public SteamWatch? Steam => _steam;

    /// <summary>Steam est ouvert quelque part alors que des jeux sont cochés : on ne peut pas commencer.</summary>
    public string? SteamText { get => _steamText; private set { if (Set(ref _steamText, value)) Raise(nameof(CanCloseSteam)); } }

    /// <summary>C'est sur ce PC qu'il est ouvert : le bouton peut le fermer.</summary>
    public bool CanCloseSteam => SteamText is not null && _steam is { IsRunning: true };

    private IEnumerable<ChoiceRow> Rows => Groups.SelectMany(g => g.Rows);

    public Fact? Total { get => _total; private set => Set(ref _total, value); }

    /// <summary>Place libre sur le ou les disques du nouveau PC qui vont servir.</summary>
    public Fact? Space { get => _space; private set => Set(ref _space, value); }
    public Fact? Duration { get => _duration; private set => Set(ref _duration, value); }

    /// <summary>La place manque sur le nouveau PC : on ne peut pas commencer.</summary>
    public string? MissingText { get => _missingText; private set => Set(ref _missingText, value); }

    /// <summary>Proposition toute faite pour que tout tienne, en utilisant un autre disque.</summary>
    public string? SuggestionText { get => _suggestionText; private set => Set(ref _suggestionText, value); }

    /// <summary>Conseil de brancher un câble, avec le gain attendu.</summary>
    public string? CableText { get => _cableText; private set => Set(ref _cableText, value); }

    public string? CloudText { get => _cloudText; private set => Set(ref _cloudText, value); }

    /// <summary>Un dossier personnel est introuvable sur le nouveau PC : où iront les fichiers.</summary>
    public string? FolderText { get => _folderText; private set => Set(ref _folderText, value); }

    /// <summary>La liaison est coupée depuis un moment : que faire.</summary>
    public string? CutText { get => _cutText; private set => Set(ref _cutText, value); }

    /// <summary>Pourquoi « Commencer le transfert » ne répond pas, écrit juste à côté. Null si le bouton est actif, ou si un message l'explique déjà.</summary>
    public string? WaitText { get => _waitText; private set => Set(ref _waitText, value); }

    private void LookAtLink()
    {
        bool mute = _session.IsMute;
        string? advice = _advice.Look(_session.IsConnected && !mute, _session.NeedsNewCode);
        CutText = advice is null ? null
            : mute && !_session.NeedsNewCode ? $"Le nouveau PC ne répond pas comme prévu. Là-bas, fermez PC Switch et rouvrez-le. En haut de sa fenêtre, vous devez lire « {AppVersion.Title} », comme ici."
            : "La liaison est coupée. " + advice;
        ShowObstacle();
    }

    /// <summary>Le transfert n'a pas pu commencer, ou l'analyse s'est arrêtée.</summary>
    public string? Problem { get => _problem; private set => Set(ref _problem, value); }

    public bool IsStarting
    {
        get => _isStarting;
        private set
        {
            if (!Set(ref _isStarting, value)) return;
            Raise(nameof(StartText));
            ShowObstacle();
            ((RelayCommand)AddFolderCommand).Refresh();
        }
    }

    public string StartText => IsStarting ? "Préparation…" : "Commencer le transfert";

    public bool IsAnalysing => Rows.Any(r => r.IsChecked && !r.IsReady);

    /// <summary>Ce qui empêche de commencer. Null = le bouton est actif ; vide = la page le dit déjà ailleurs, en plus gros.</summary>
    private string? FindObstacle()
    {
        if (IsStarting || Problem is not null || MissingText is not null || SteamText is not null) return "";
        int waiting = Rows.Count(r => r.IsChecked && !r.IsReady);
        if (waiting > 0) return $"Analyse en cours, encore {Fr.Count(waiting, "élément", "éléments")}. Le bouton s'activera ensuite.";
        if (!Rows.Any(r => r.IsTaken)) return "Cochez au moins un élément pour pouvoir commencer.";
        if (_session is { IsConnected: true, Peer: not null }) return null;
        return CutText is not null ? "" : _session.IsConnected ? "En attente de la réponse du nouveau PC…" : "Liaison coupée, nouvel essai… Le bouton s'activera dès que le nouveau PC répondra.";
    }

    private void ShowObstacle()
    {
        string? obstacle = FindObstacle();
        WaitText = obstacle is "" ? null : obstacle;
        _start.Refresh();
    }

    // ---- Lignes ----

    private ChoiceGroup GroupOf(SourceProposal proposal) => proposal.Group switch
    {
        SourceGroup.Personal => Groups[0],
        SourceGroup.Games => Groups[2],
        SourceGroup.Settings => Groups[3],
        _ => Groups[1],
    };

    private ChoiceRow AddRow(SourceProposal proposal, Action<ChoiceRow>? remove)
    {
        var row = new ChoiceRow(proposal, _env.Folders.IsInCloud(proposal.Path), Recalculate, remove);
        GroupOf(proposal).Rows.Add(row);
        return row;
    }

    private void OnProgress(int id, ScanTotals totals, bool done)
    {
        if (_isDisposed || Rows.FirstOrDefault(r => r.Proposal.Id == id) is not { } row) return;
        row.Update(totals, done);
        if (done && row.IsEmpty && row.Proposal.HideWhenEmpty) GroupOf(row.Proposal).Rows.Remove(row);
        Recalculate();
    }

    private void AddFolder()
    {
        if (_env.Dialogs.PickFolder("Choisissez un dossier à copier") is not { } folder) return;
        var (proposal, refusal) = _catalog.Choose(folder);
        // Pourquoi le dossier désigné n'a pas été ajouté : dit là où se trouve le bouton.
        Groups[1].Say(proposal is not null ? null : refusal == Reason.CoveredElsewhere ? "Ce dossier est déjà dans la liste." : "Ce dossier ne peut pas être copié. " + Reasons.Describe(refusal), isProblem: true);
        if (proposal is null) return;
        AddRow(proposal, RemoveRow);
        _analysis.Add(proposal);
        Refresh();
    }

    private void RemoveRow(ChoiceRow row)
    {
        GroupOf(row.Proposal).Rows.Remove(row);
        _catalog.Remove(row.Proposal);
        _analysis.Remove(row.Proposal.Id);
        Recalculate();
    }

    // ---- Favoris, fond d'écran, logiciels ----

    private void Prepare(ExtraWork work) => work.Running = PrepareAsync(work);

    /// <summary>Lance la préparation en arrière-plan, dans ce dossier.</summary>
    private Task<PreparedExtra?> Write(ExtraWork work, SourceProposal proposal)
    {
        var writing = Task.Run(() => _extras.PrepareAsync(proposal, _stopExtras.Token));
        work.Writing = writing;
        return writing;
    }

    private async Task PrepareAsync(ExtraWork work)
    {
        PreparedExtra? ready;
        try
        {
            ready = await Write(work, work.Row.Proposal);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            Log.Write("Préparation : " + work.Row.Title, e);
            if (!_isDisposed) Problem = CannotWrite;
            return;
        }
        if (_isDisposed) return;
        work.Ready = ready;
        if (ready is null)
        {
            // Rien de ce genre sur ce PC.
            _works.Remove(work);
            GroupOf(work.Row.Proposal).Rows.Remove(work.Row);
            _catalog.Remove(work.Row.Proposal);
        }
        else
        {
            work.Row.Replace(ready.Proposal);
            _analysis.Add(ready.Proposal);
        }
        Recalculate();
    }

    /// <summary>Refait un essai pour ce qu'un programme ouvert retenait, sans toucher à ce qui est déjà prêt tant qu'il n'y a pas mieux.</summary>
    private void RetryExtras()
    {
        if (_isDisposed || IsStarting) return;
        foreach (var work in _works.Where(w => w.Ready is { IsWorthRetrying: true } && w.Running.IsCompleted && w.Row.IsReady).ToList()) work.Running = RetryAsync(work, work.Ready!);
    }

    private async Task RetryAsync(ExtraWork work, PreparedExtra known)
    {
        try
        {
            var trial = await Write(work, work.Row.Proposal with { Path = work.Row.Proposal.Path + ".essai" });
            if (_isDisposed || trial is null || trial.Proposal.Unreadable.Count >= known.Proposal.Unreadable.Count) return;
            await PrepareAsync(work);
        }
        catch (Exception e) when (e is OperationCanceledException or System.IO.IOException or UnauthorizedAccessException)
        {
            // Ce qui était prêt le reste.
        }
    }

    private async void ExplainPasswords() => await _shell.AskAsync(new Question("Retrouver vos mots de passe",
        """
        Windows les verrouille sur cet ancien PC : une copie serait illisible. Votre navigateur sait les transférer lui-même, avec un compte gratuit.

        Sur cet ancien PC, ouvrez-le et connectez-vous. Dans Chrome et Edge, cliquez sur la petite icône ronde de profil, puis acceptez la synchronisation. Dans Firefox, ouvrez le menu, puis « Se connecter ».

        Connectez-vous ensuite au même compte sur le nouveau PC : mots de passe et favoris reviendront tout seuls.
        """, "J'ai compris", null));

    // ---- Steam ----

    /// <summary>Ce que le nouveau PC sait faire des jeux : sans Steam, il n'a nulle part où les ranger.</summary>
    private void RefreshGames(NewPcHello peer)
    {
        if (_steam is null) return;
        bool unknown = peer.Steam is null, missing = peer.Steam is not { IsInstalled: true };
        foreach (var row in Groups[2].Rows.Where(r => r.Kind == RootKind.SteamGame))
        {
            row.IsBlocked = missing;
            row.IsAlreadyThere = !missing && row.Proposal.SteamApps.All(peer.Steam!.Games.Contains);
        }
        Groups[2].Say(unknown ? "PC Switch regarde si Steam est installé sur le nouveau PC…" : missing ? "Steam n'est pas installé sur le nouveau PC. Installez-le là-bas pour pouvoir cocher vos jeux : la page affichée sur le nouveau PC a un bouton pour cela." : null);
    }

    private string? SteamAdvice(bool hasGames) => !hasGames ? null
        : _steam is { Text: { } here } ? here
        : _session.Peer?.Steam is { IsRunning: true } ? "Steam est ouvert sur le nouveau PC. Fermez-le là-bas pour pouvoir copier vos jeux : la page affichée sur le nouveau PC a un bouton pour cela."
        : null;

    // ---- Place et durée ----

    /// <summary>La liaison ou le nouveau PC a changé (disque branché, câble…).</summary>
    public void Refresh()
    {
        if (_isDisposed) return;
        // Un refus déjà expliqué ne doit pas annuler l'essai suivant.
        if (_session.Problem is { } problem && IsStarting && !ReferenceEquals(problem, _explained)) OnRefused(problem);
        if (_session.Peer is { } peer)
        {
            foreach (var row in Rows) row.OfferDrives(DrivesFor(peer, row.Kind));
            RefreshGames(peer);
            if (_session.IsConnected && _session.Path is { } path && path != _measuredPath && !_isMeasuring && !IsStarting) Measure(path);
        }
        Recalculate();
        LookAtLink();
    }

    private static string NameOf(DriveSpace drive) => $"Disque {drive.Root[..2]}" + (string.IsNullOrWhiteSpace(drive.Label) ? "" : $" ({drive.Label.Trim()})");

    private static string UsualDrive(NewPcHello peer, RootKind kind) =>
        peer.Places.FirstOrDefault(p => p.Kind == kind)?.DriveRoot ?? peer.Drives.FirstOrDefault()?.Root ?? "";

    private static IReadOnlyList<DriveChoice> DrivesFor(NewPcHello peer, RootKind kind)
    {
        string usual = UsualDrive(peer, kind);
        var normal = peer.Drives.FirstOrDefault(d => d.Root.Equals(usual, StringComparison.OrdinalIgnoreCase));
        return
        [
            new DriveChoice(null, normal is null ? "Emplacement habituel" : NameOf(normal)),
            .. peer.Drives.Where(d => d != normal).Select(d => new DriveChoice(d.Root, NameOf(d))),
        ];
    }

    private async void Measure(NetworkPath path)
    {
        _isMeasuring = true;
        _measuredPath = path;
        try
        {
            _speed = await _session.MeasureSpeedAsync() ?? _speed;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _isMeasuring = false;
        }
        if (!_isDisposed) Recalculate();
    }

    private void Recalculate()
    {
        if (_isDisposed) return;
        var taken = Rows.Where(r => r.IsTaken).ToList();
        long files = taken.Sum(r => r.Files), bytes = taken.Sum(r => r.Bytes);
        Total = taken.Count == 0 ? new Fact("Rien", "n'est coché") : new Fact(Fr.Size(bytes) + (IsAnalysing ? "…" : ""), "à copier, " + Fr.Files(files));
        var peer = _session.Peer;
        string DriveOf(ChoiceRow row) => row.OtherDrive ?? UsualDrive(peer!, row.Kind);

        _suggestion.Clear();
        string? missing = null, suggestion = null;
        if (peer is null)
        {
            Space = null;
        }
        else
        {
            var used = taken.Select(DriveOf).Append(UsualDrive(peer, RootKind.Documents)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var usedDrives = peer.Drives.Where(d => used.Contains(d.Root, StringComparer.OrdinalIgnoreCase)).ToList();
            // Le nouveau PC n'a pas encore pu lire ses disques : il vérifiera lui-même la place au départ.
            Space = usedDrives.Count == 0 ? new Fact("…", "place libre en cours de lecture") : new Fact(string.Join(" + ", usedDrives.Select(d => Fr.Size(d.Free))),
                peer.Drives.Count == 1 ? "libres sur le nouveau PC" : $"libres sur {Fr.List([.. usedDrives.Select(d => d.Root[..2])])}" + (usedDrives.Count == 1 ? " du nouveau PC" : ""));
            var drives = peer.Drives.Select(d => new LocalDrive(d.Root, d.Label, d.Free, d.Total)).ToList();
            if (DestinationPlanner.FirstTooSmall(drives, taken.Select(r => (DriveOf(r), r.Bytes))) is { } small)
            {
                long needed = taken.Where(r => DriveOf(r).Equals(small.Root, StringComparison.OrdinalIgnoreCase)).Sum(r => r.Bytes);
                long lacking = needed - (long)(small.Free * DestinationPlanner.UsableShare);
                Space = Space! with { IsBad = true };
                missing = $"Il manque {Fr.Size(lacking)} sur le disque {small.Root[..2]} du nouveau PC, dont 10\u00A0% restent libres par sécurité.";
                suggestion = Suggest(taken, drives, small, DriveOf);
                missing += suggestion is null ? " Décochez des éléments, libérez de la place ou branchez un disque externe au nouveau PC." : "";
            }
        }
        MissingText = missing;
        SuggestionText = suggestion;

        Duration = bytes == 0 && files == 0 || peer is null ? null
            : _speed is { } speed ? DurationEstimate.For(files, bytes, speed) is { TotalMinutes: >= 1 } time ? new Fact(Fr.ShortDuration(time), "environ") : new Fact("1\u00A0min", "ou moins")
            : new Fact("…", "calcul de la durée");
        CableText = CableAdvice(files, bytes);
        CloudText = CloudAdvice(peer, taken);
        FolderText = FolderAdvice(peer, taken);
        // Un seul obstacle à la fois : d'abord la place.
        SteamText = missing is null ? SteamAdvice(taken.Exists(r => r.Kind == RootKind.SteamGame)) : null;
        Raise(nameof(CanCloseSteam));
        foreach (var group in Groups) group.Refresh();
        Raise(nameof(IsAnalysing));
        ShowObstacle();
    }

    /// <summary>Cherche des éléments à ranger sur un autre disque pour que tout tienne, en commençant par les plus gros.</summary>
    private string? Suggest(List<ChoiceRow> taken, List<LocalDrive> drives, LocalDrive small, Func<ChoiceRow, string> driveOf)
    {
        var place = taken.ToDictionary(r => r, driveOf);
        bool Fits(string root) => DestinationPlanner.Fits(place.Where(p => p.Value.Equals(root, StringComparison.OrdinalIgnoreCase)).Sum(p => p.Key.Bytes), drives.First(d => d.Root.Equals(root, StringComparison.OrdinalIgnoreCase)).Free);
        foreach (var row in taken.Where(r => driveOf(r).Equals(small.Root, StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.Bytes))
        {
            if (Fits(small.Root)) break;
            foreach (var other in drives.Where(d => d != small).OrderByDescending(d => d.Free))
            {
                place[row] = other.Root;
                if (Fits(other.Root))
                {
                    _suggestion.Add((row, other.Root));
                    break;
                }
                place[row] = small.Root;
            }
        }
        if (!Fits(small.Root) || _suggestion.Count == 0)
        {
            _suggestion.Clear();
            return null;
        }
        return string.Join(", ", _suggestion.GroupBy(s => s.Root).Select(g => $"Ranger {Fr.List([.. g.Select(s => s.Row.Title)])} sur {g.Key[..2]}"));
    }

    private void ApplySuggestion()
    {
        foreach (var (row, root) in _suggestion.ToList()) row.Drive = row.Drives.FirstOrDefault(d => d.Root == root);
    }

    private string? CableAdvice(long files, long bytes)
    {
        if (_session.Path?.Kind != LinkKind.WiFi) return null;
        const string always = "Vous êtes en Wi-Fi. Un câble réseau branché directement entre les deux PC serait bien plus rapide.";
        const string how = " Vous pouvez le brancher maintenant ou en cours de route : PC Switch l'utilisera tout seul.";
        if (_speed is not { } speed || bytes == 0) return always + how;
        var now = DurationEstimate.For(files, bytes, speed);
        var cable = DurationEstimate.For(files, bytes, CableSpeed);
        // En dessous de quelques minutes, ou sans vrai gain, le conseil n'aide personne.
        if (now < TimeSpan.FromMinutes(5) || now.TotalSeconds < cable.TotalSeconds * 1.3) return null;
        return $"Vous êtes en Wi-Fi. Avec un câble réseau branché directement entre les deux PC, il faudrait environ {Fr.Duration(cable)} au lieu de {Fr.Duration(now)}." + how;
    }

    private static string? CloudAdvice(NewPcHello? peer, List<ChoiceRow> taken)
    {
        if (peer is null) return null;
        var kept = taken.Where(r => r.OtherDrive is null && peer.Places.Any(p => p.Kind == r.Kind && p.KeptOutOfCloud)).Select(r => r.Title).ToList();
        return kept.Count == 0 ? null : $"Sur le nouveau PC, {Fr.List(kept)} {(kept.Count == 1 ? "est relié" : "sont reliés")} à OneDrive. Pour que rien ne parte sur Internet, vos fichiers seront rangés dans un dossier « Ancien PC », juste à côté.";
    }

    private static string? FolderAdvice(NewPcHello? peer, List<ChoiceRow> taken)
    {
        if (peer is null) return null;
        var lost = taken.Where(r => r.OtherDrive is null && peer.Places.Any(p => p.Kind == r.Kind && p.FolderMissing)).Select(r => r.Title).ToList();
        return lost.Count == 0 ? null : $"Sur le nouveau PC, Windows ne trouve pas {(lost.Count == 1 ? "le dossier" : "les dossiers")} {Fr.List([.. lost])}. Vos fichiers seront rangés dans un dossier « Ancien PC », avec vos dossiers personnels.";
    }

    // ---- Départ ----

    private async Task StartAsync()
    {
        Problem = null;
        IsStarting = true;
        // Un nouvel essai en cours réécrit des fichiers à copier : on le laisse finir.
        await Task.WhenAll(_works.Where(w => w.Row.IsTaken).Select(w => w.Running));
        if (_isDisposed) return;
        if (!Rows.Any(r => r.IsTaken) || IsAnalysing)
        {
            // Le nouvel essai a changé quelque chose à l'instant : l'analyse le recompte, le bouton redeviendra actif.
            IsStarting = false;
            return;
        }
        var taken = Rows.Where(r => r.IsTaken).ToList();
        var chosen = taken.Select(r => r.Proposal.Id).ToHashSet();
        static string PathOf(ChoiceRow row) => RootKinds.IsPrepared(row.Kind) ? "" : row.Proposal.Path;
        var roots = taken.Select(r => new ChosenRoot(r.Proposal.Id, r.Kind, r.Title, PathOf(r), r.Files, r.Bytes, r.OtherDrive)).ToList();
        var notChosen = Rows.Where(r => !r.IsTaken && !r.IsEmpty).Select(r => new NotChosenItem(r.Title, PathOf(r), r.Files, r.Bytes)).ToList();
        var prepared = _works.Where(w => w.Row.IsTaken).Select(w => w.Ready).ToList();
        var request = new StartTransfer(roots, notChosen)
        {
            Software = prepared.Select(p => p?.Software).FirstOrDefault(s => s is not null),
            Wallpaper = prepared.Select(p => p?.Wallpaper).FirstOrDefault(s => s is not null),
        };
        try
        {
            await Task.Run(() =>
            {
                _analysis.Suspend();
                _analysis.Select(chosen);
                _manifest.Flush();
                _session.Begin(_manifest, request); // La liste appartient désormais au transfert.
            });
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        {
            Log.Write("Départ du transfert", e);
            IsStarting = false;
            Problem = CannotWrite;
        }
    }

    private void OnRefused(StartProblem problem)
    {
        _explained = problem;
        IsStarting = false;
        _analysis.Resume();
        Problem = problem.Kind switch
        {
            StartProblemKind.NotEnoughSpace => "Il n'y a plus assez de place sur le nouveau PC. Libérez de la place ou décochez des éléments.",
            StartProblemKind.UnknownDrive => $"Le disque {problem.Detail} n'est plus branché au nouveau PC. Rebranchez-le ou choisissez-en un autre.",
            StartProblemKind.SteamOpen => "Steam vient de s'ouvrir sur le nouveau PC. Fermez-le là-bas, puis réessayez.",
            _ => $"Le nouveau PC refuse l'écriture dans « {problem.Detail} ». Sa protection contre les logiciels malveillants bloque peut-être ce dossier (Sécurité Windows, « Accès contrôlé aux dossiers »).",
        };
    }

    /// <summary>Terminée quand l'analyse et les préparations ont fini d'écrire.</summary>
    public Task Closed { get; private set; } = Task.CompletedTask;

    public override void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        base.Dispose();
        _stopExtras.Cancel();
        var writing = Task.WhenAll(_works.Select(w => w.Writing));
        Closed = Task.Run(async () =>
        {
            // Plus rien ne doit écrire dans le dossier de travail quand il sera effacé.
            await writing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _analysis.Dispose();
            if (_session.Manifest != _manifest) _manifest.Dispose();
        });
    }
}
