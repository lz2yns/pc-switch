using PcSwitch.Core.Engine;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Report;

/// <summary>Les chiffres du bilan et la phrase qui les résume : les mêmes sur les deux PC et dans le rapport.</summary>
/// <param name="Failed">Fichiers de la liste qui n'ont pas pu être copiés.</param>
/// <param name="Unreadable">Éléments que l'ancien PC n'a pas pu ouvrir dès l'analyse (dossier interdit, nom abîmé).</param>
/// <param name="Online">Fichiers qui n'existaient qu'en ligne.</param>
/// <param name="Remaining">Fichiers pas encore traités quand le transfert a été arrêté.</param>
public sealed record Balance(long Copied, long CopiedBytes, long Identical, long Failed, long Unreadable, long Online, long Remaining)
{
    public static Balance Of(TransferJournal journal)
    {
        var totals = journal.ReadTotals();
        var skipped = journal.CountSkipped();
        return new Balance(totals.CopiedFiles, totals.CopiedBytes, totals.IdenticalFiles, totals.FailedFiles, skipped.Where(s => Reasons.IsError(s.Key)).Sum(s => s.Value),
            skipped.GetValueOrDefault(Reason.OnlineOnly) + totals.NotCopiedFiles, totals.Files - totals.FinishedFiles);
    }

    public static Balance Of(TransferSnapshot progress) => new(progress.CopiedFiles, progress.CopiedBytes, progress.IdenticalFiles, progress.FailedFiles, progress.UnreadableItems,
        progress.OnlineOnlyFiles + progress.NotCopiedFiles, progress.Files - progress.DoneFiles);

    /// <summary>Tout ce que l'utilisateur attendait et qui n'est pas arrivé.</summary>
    public long Problems => Failed + Unreadable;

    /// <summary>« 3 fichiers », ou « 5 éléments » quand des dossiers entiers sont concernés.</summary>
    public string ProblemsText => Unreadable > 0 ? Fr.Count(Problems, "élément", "éléments") : Fr.Files(Problems);

    /// <summary>« Tout a été copié » ne s'écrit que si c'est vrai.</summary>
    public string Sentence => Problems > 0 ? "Tout le reste a été copié, puis vérifié."
        : Online > 0 ? "Tout ce qui se trouvait vraiment sur l'ancien PC a été copié, puis vérifié."
        : "Tout ce que vous avez choisi a été copié, puis vérifié.";
}
