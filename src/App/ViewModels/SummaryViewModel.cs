using System.IO;
using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Report;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

public enum LineKind { Good, Neutral, Bad }

public sealed record SummaryLine(LineKind Kind, string Figure, string Label, string Explanation)
{
    /// <summary>Ce que lit un lecteur d'écran en arrivant sur la ligne.</summary>
    public override string ToString() => $"{Figure} {Label}. {Explanation}";
}

public sealed class PlaceLine(ResultPlace place, Action<string> open)
{
    public string Label => place.Label;
    public string Folder => place.Path;
    public ICommand OpenCommand { get; } = new RelayCommand(() => open(place.Path));
    public override string ToString() => Label;
}

/// <summary>Écran 6 : le bilan. Complet sur le nouveau PC, résumé sur l'ancien.</summary>
public sealed class SummaryViewModel : PageViewModel
{
    private readonly AppEnvironment _env;
    private readonly PcRole _role;
    private readonly Balance _balance;
    private readonly bool _completed;
    private readonly RelayCommand _retry;
    private bool _canRetry, _isReachable = true;
    private string? _savedText;

    /// <param name="results">Bilan détaillé, connu seulement du nouveau PC. Null aussi si le journal n'a pas pu être relu.</param>
    /// <param name="progress">Derniers totaux connus, utilisés quand il n'y a pas de bilan détaillé.</param>
    /// <param name="retry">Relance les fichiers en erreur ; null si ce n'est plus possible.</param>
    public SummaryViewModel(AppEnvironment env, PcRole role, TransferResults? results, TransferSnapshot progress, bool completed, Action? retry, Func<Task> finish)
    {
        _env = env;
        _role = role;
        Results = results;
        _balance = results?.Balance ?? Balance.Of(progress);
        _completed = completed;
        _canRetry = retry is not null;
        _retry = new RelayCommand(() => retry?.Invoke(), () => CanRetry && IsReachable);
        FinishCommand = new AsyncCommand(finish);
        OpenReportCommand = new RelayCommand(() => env.Dialogs.Open(Results!.ReportFile!));
        SaveReportCommand = new RelayCommand(SaveReport);
        Places = [.. (results?.Places ?? []).Select(p => new PlaceLine(p, env.Dialogs.Open))];
        Lines = [.. BuildLines()];
        // Le rapport n'a pas pu être enregistré tout seul : le dire tout de suite.
        if (results is { ReportFile: null }) _savedText = "Le rapport n'a pas pu être enregistré tout seul. Choisissez un emplacement, par exemple une clé USB.";
    }

    public TransferResults? Results { get; }
    public IReadOnlyList<SummaryLine> Lines { get; }
    public IReadOnlyList<PlaceLine> Places { get; }
    public IReadOnlyList<ResultFailure> Failures => Results?.Failures ?? [];

    /// <summary>Ce que PC Switch ne peut pas faire à la place de l'utilisateur.</summary>
    public IReadOnlyList<NextStep> NextSteps => Results?.NextSteps ?? [];

    /// <summary>Annoncé en haut de la page : la liste elle-même se trouve plus bas, hors de vue.</summary>
    public string? NextStepsText => NextSteps.Count switch
    {
        0 => null,
        1 => "Il vous reste une chose à faire. Elle est expliquée plus bas et dans le rapport.",
        var n => $"Il vous reste {Fr.Number(n)} choses à faire. Elles sont expliquées plus bas et dans le rapport.",
    };

    public ICommand RetryCommand => _retry;
    public ICommand FinishCommand { get; }
    public ICommand OpenReportCommand { get; }
    public ICommand SaveReportCommand { get; }

    public bool IsOld => _role == PcRole.Old;
    public bool HasFailureList => Failures.Count > 0;
    public bool HasReport => Results is not null;

    /// <summary>Sur le nouveau PC, le détail aurait dû être là : ne pas laisser croire qu'il n'y a rien à dire.</summary>
    public bool IsReportMissing => !IsOld && Results is null;
    public bool HasSavedReport => Results?.ReportFile is not null;
    public bool HasPlaces => Places.Count > 0;
    public bool HasNextSteps => NextSteps.Count > 0;

    public string Title => !_completed ? "Transfert arrêté" : _balance.Problems > 0 ? $"Terminé, sauf {_balance.ProblemsText}" : "C'est terminé";
    public string Lead => _completed ? _balance.Sentence : "Ce qui a été copié reste sur le nouveau PC. Le reste est toujours sur l'ancien.";
    public string? MoreFailuresText => _balance.Problems > Failures.Count && HasFailureList ? $"Et {Fr.Count(_balance.Problems - Failures.Count, "autre", "autres")}, dans le rapport." : null;

    public string? SavedText
    {
        get => _savedText ?? (HasSavedReport ? "Le rapport complet est enregistré dans le dossier « Ancien PC »." : null);
        private set => Set(ref _savedText, value);
    }

    /// <summary>Réessayer demande que l'ancien PC soit encore là. Un dossier illisible dès l'analyse ne peut pas être redemandé seul.</summary>
    public bool CanRetry
    {
        get => _canRetry && _balance.Failed > 0;
        private set
        {
            _canRetry = value;
            Raise(nameof(CanRetry), nameof(RetryIsOver), nameof(IsOutOfReach));
            _retry.Refresh();
        }
    }

    public bool RetryIsOver => _balance.Failed > 0 && !CanRetry && _completed;

    /// <summary>Faux quand l'autre PC ne répond plus : il ne recevrait pas la demande de nouvel essai.</summary>
    public bool IsReachable
    {
        get => _isReachable;
        set
        {
            if (!Set(ref _isReachable, value)) return;
            Raise(nameof(IsOutOfReach));
            _retry.Refresh();
        }
    }

    public bool IsOutOfReach => CanRetry && !IsReachable;

    /// <summary>L'ancien PC est parti : ses fichiers ne peuvent plus être redemandés.</summary>
    public void PeerIsGone() => CanRetry = false;

    private IEnumerable<SummaryLine> BuildLines()
    {
        var b = _balance;
        string left = IsOld ? "Toujours sur cet ancien PC. Les raisons sont affichées sur le nouveau." : HasFailureList ? "Toujours sur l'ancien PC, avec la raison ci-dessous." : "Toujours sur l'ancien PC.";
        yield return new SummaryLine(LineKind.Good, Fr.Number(b.Copied), b.Copied < 2 ? "fichier copié" : "fichiers copiés", b.Copied == 0 ? "" : $"{Fr.Size(b.CopiedBytes)}, vérifiés un par un.");
        if (b.Identical > 0) yield return new SummaryLine(LineKind.Neutral, Fr.Number(b.Identical), b.Identical < 2 ? "fichier ignoré" : "fichiers ignorés", "Déjà présents à l'identique sur le nouveau PC.");
        yield return new SummaryLine(b.Failed > 0 ? LineKind.Bad : LineKind.Neutral, Fr.Number(b.Failed), "en erreur", b.Failed > 0 ? left : b.Unreadable > 0 ? "" : "Aucun problème rencontré.");
        if (b.Unreadable > 0) yield return new SummaryLine(LineKind.Bad, Fr.Number(b.Unreadable), b.Unreadable < 2 ? "élément illisible" : "éléments illisibles", "Windows a refusé de les ouvrir sur l'ancien PC, où ils se trouvent toujours.");
        if (!_completed && b.Remaining > 0) yield return new SummaryLine(LineKind.Bad, Fr.Number(b.Remaining), b.Remaining < 2 ? "pas encore copié" : "pas encore copiés", "Toujours sur l'ancien PC.");
        if (b.Online > 0) yield return new SummaryLine(LineKind.Neutral, Fr.Number(b.Online), b.Online < 2 ? "fichier resté en ligne" : "fichiers restés en ligne", "Ils n'étaient pas sur l'ancien PC. Connectez-vous à OneDrive, ou au service qui les garde, pour les retrouver.");
        if (Results is { RenamedFiles: > 0 and var renamed }) yield return new SummaryLine(LineKind.Neutral, Fr.Number(renamed), renamed < 2 ? "fichier renommé" : "fichiers renommés", "Un fichier différent portait déjà ce nom : les deux ont été gardés, le nouveau venu avec « (ancien PC) ».");
    }

    private void SaveReport()
    {
        if (Results is not { } results || _env.Dialogs.PickReportFile(TransferResults.SuggestedName(DateTime.Now) + ".html") is not { } file) return;
        try
        {
            if (results.ReportFile is not { } existing) File.WriteAllBytes(file, results.UnsavedReport!);
            // Windows a déjà demandé s'il fallait remplacer. Choisir le rapport déjà enregistré ne demande rien de plus.
            else if (!string.Equals(Path.GetFullPath(existing), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase)) File.Copy(existing, file, overwrite: true);
            SavedText = $"Rapport enregistré : {file}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Export du rapport", e);
            SavedText = "Impossible d'enregistrer à cet endroit. Essayez ailleurs, par exemple sur le Bureau.";
        }
    }
}
