using System.Net;
using System.Text;
using System.Text.Json;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Report;

/// <summary>Résultat de la réinstallation d'un logiciel, pour le rapport.</summary>
public sealed record SoftwareLine(string Name, string Outcome, bool NeedsAttention);

public sealed record ReportDetails
{
    public required string OldPc { get; init; }
    public required string NewPc { get; init; }
    public required DateTime When { get; init; }

    /// <summary>Faux si le transfert a été arrêté avant la fin.</summary>
    public required bool Completed { get; init; }
    public IReadOnlyList<NotChosenItem> NotChosen { get; init; } = [];
    public IReadOnlyList<SoftwareLine> Software { get; init; } = [];
    public IReadOnlyList<NextStep> NextSteps { get; init; } = [];
}

/// <summary>
/// Le rapport remis à l'utilisateur : une page autonome, lisible sans Internet. Tout fichier non copié y figure avec sa raison.
/// Écrit au fil de l'eau, car la liste peut être très longue.
/// </summary>
public static class HtmlReport
{
    /// <summary>Au-delà, un tableau ralentirait le navigateur : la liste passe en texte simple.</summary>
    private const int MaxRows = 2000;

    internal const string Style = """
        :root{color-scheme:light dark;--fond:#f7f8fa;--carte:#fff;--encre:#17202c;--doux:#4b5768;--trait:#d5dae2;--accent:#0b5c75;--rouge:#b42318;--rouge-doux:#fbe3e0;--vert:#1b7440;--vert-doux:#ddf1e4}
        @media(prefers-color-scheme:dark){:root{--fond:#11161c;--carte:#1a212a;--encre:#eef2f7;--doux:#a9b5c4;--trait:#333e4c;--accent:#7ccbe3;--rouge:#ff9c92;--rouge-doux:#3d1a17;--vert:#7bd69a;--vert-doux:#16321f}}
        *{box-sizing:border-box}body{margin:0;background:var(--fond);color:var(--encre);font:18px/1.55 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif}
        main{max-width:60rem;margin:0 auto;padding:3rem 1.5rem 5rem}h1{font-size:2.1rem;line-height:1.2;margin:0 0 .4rem}h2{font-size:1.4rem;margin:3rem 0 .5rem}
        p{margin:.4rem 0 1rem;max-width:44rem}.doux{color:var(--doux)}.bilan{padding:1rem 1.25rem;border-radius:12px;margin:1.5rem 0}
        .ok{background:var(--vert-doux);color:var(--vert)}.ko{background:var(--rouge-doux);color:var(--rouge)}.bilan strong{font-size:1.2rem}
        .cadre{overflow-x:auto;background:var(--carte);border:1px solid var(--trait);border-radius:12px}table{border-collapse:collapse;width:100%}
        th,td{text-align:left;vertical-align:top;padding:.6rem 1rem;border-top:1px solid var(--trait)}tr:first-child>*{border-top:0}th{font-weight:600;color:var(--doux)}
        td.n,th.n{text-align:right;white-space:nowrap;font-variant-numeric:tabular-nums}td{overflow-wrap:anywhere}
        details{background:var(--carte);border:1px solid var(--trait);border-radius:12px;margin:.75rem 0;overflow:hidden}summary{cursor:pointer;padding:.8rem 1.1rem;font-weight:600}
        summary:focus-visible{outline:3px solid var(--accent);outline-offset:-3px}details p{padding:0 1.1rem;margin:0 0 .8rem}details table{border-top:1px solid var(--trait)}
        pre{margin:0;padding:1rem 1.1rem;border-top:1px solid var(--trait);overflow-x:auto;font:16px/1.5 Consolas,monospace}
        @media print{body{background:#fff;font-size:12px}details:not([open])>*{display:block}}
        """;

    public static void Write(string file, TransferJournal journal, ReportDetails details)
    {
        using var stream = new FileStream(LongPath.Extend(file), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
        Write(stream, journal, details);
    }

    public static void Write(Stream stream, TransferJournal journal, ReportDetails details)
    {
        using var w = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: false), leaveOpen: true);
        Write(w, journal, details);
    }

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    private static void Write(TextWriter w, TransferJournal journal, ReportDetails details)
    {
        var totals = journal.ReadTotals();
        var balance = Balance.Of(journal);
        var roots = journal.ReadRoots().ToDictionary(r => r.Id);
        var places = journal.ReadDestinations();
        // « Copié avec un autre élément » n'est pas un oubli : l'annoncer comme laissé de côté inquiéterait pour rien.
        var skipped = journal.ReadSkipped().Where(s => s.Reason != Reason.CoveredElsewhere).ToLookup(s => Reasons.IsError(s.Reason));
        long remaining = balance.Remaining;
        string Where(int root) => roots.TryGetValue(root, out var r) ? r.Label : "";

        w.Write($"""
            <!DOCTYPE html>
            <html lang="fr"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Rapport de transfert PC Switch</title><style>{Style}</style></head><body><main>
            <h1>Rapport de transfert</h1>
            <p class="doux">De « {E(details.OldPc)} » vers « {E(details.NewPc)} », le {E(Fr.DateAndTime(details.When))}.</p>
            """);

        if (remaining > 0 || !details.Completed)
            w.Write($"<div class=\"bilan ko\"><strong>Transfert arrêté avant la fin</strong>{(remaining > 0 ? $"<br>{E(Fr.Count(remaining, "fichier n'a pas été copié", "fichiers n'ont pas été copiés"))}. Tout est toujours sur l'ancien PC." : "")}</div>");
        else if (balance.Problems > 0)
            w.Write($"<div class=\"bilan ko\"><strong>{E(balance.ProblemsText)} {(balance.Problems < 2 ? "n'a pas pu être copié" : "n'ont pas pu être copiés")}</strong><br>La liste et les raisons sont juste en dessous. {E(balance.Sentence)}</div>");
        else
            w.Write($"<div class=\"bilan ok\"><strong>{E(balance.Sentence)}</strong>{(balance.Online > 0 ? $"<br>{E(Fr.Count(balance.Online, "fichier n'existait", "fichiers n'existaient"))} qu'en ligne. La liste est plus bas." : "")}</div>");

        w.Write("<div class=\"cadre\"><table>");
        Total("Copiés et vérifiés", totals.CopiedFiles, totals.CopiedBytes);
        Total("Déjà présents à l'identique, donc ignorés", totals.IdenticalFiles, totals.IdenticalBytes);
        Total("En erreur", totals.FailedFiles, totals.FailedBytes);
        if (balance.Unreadable > 0) w.Write($"<tr><td>Illisibles sur l'ancien PC</td><td class=\"n\">{E(Fr.Count(balance.Unreadable, "élément", "éléments"))}</td><td class=\"n\"></td></tr>");
        if (totals.NotCopiedFiles > 0) Total("Laissés de côté en cours de route", totals.NotCopiedFiles, totals.NotCopiedBytes);
        if (remaining > 0) Total("Pas encore copiés à l'arrêt", remaining, Math.Max(0, totals.Bytes - totals.FinishedBytes));
        w.Write("</table></div>");
        void Total(string label, long files, long bytes) =>
            w.Write($"<tr><td>{E(label)}</td><td class=\"n\">{E(Fr.Files(files))}</td><td class=\"n\">{E(Fr.Size(bytes))}</td></tr>");

        if (balance.Problems > 0)
        {
            w.Write("<h2>Ce qui est en erreur</h2><p>Ces éléments sont toujours sur l'ancien PC. Gardez-le tant que vous en avez besoin.</p>");
            if (totals.FailedFiles > 0) WriteFiles(w, null, open: true, totals.FailedFiles, visit => journal.Visit(FileState.Failed, visit), Where, withReason: true);
            WriteSkipped(w, skipped[true], Where);
        }
        if (details.NextSteps.Count > 0)
        {
            w.Write("<h2>Ce qu'il vous reste à faire</h2><div class=\"cadre\"><table>");
            foreach (var step in details.NextSteps) w.Write($"<tr><th>{E(step.Title)}</th><td>{E(step.Text)}</td></tr>");
            w.Write("</table></div>");
        }
        if (totals.NotCopiedFiles > 0)
        {
            w.Write("<h2>Fichiers laissés de côté en cours de route</h2>");
            WriteFiles(w, null, open: true, totals.NotCopiedFiles, visit => journal.Visit(FileState.NotCopied, visit), Where, withReason: true);
        }
        if (remaining > 0)
        {
            w.Write("<h2>Pas encore copiés quand le transfert a été arrêté</h2>");
            WriteFiles(w, $"Voir la liste ({Fr.Files(remaining)})", open: false, remaining, visit =>
            {
                foreach (var state in new[] { FileState.Pending, FileState.InProgress, FileState.Verified }) journal.Visit(state, visit);
            }, Where, withReason: false);
        }

        w.Write("<h2>Où retrouver vos affaires sur le nouveau PC</h2><div class=\"cadre\"><table><tr><th>Élément</th><th>Emplacement</th><th class=\"n\">Fichiers</th><th class=\"n\">Taille</th></tr>");
        foreach (var root in roots.Values)
            w.Write($"<tr><td>{E(root.Label)}</td><td>{E(places.TryGetValue(root.Id, out var place) ? LongPath.Strip(place) : "")}</td><td class=\"n\">{E(Fr.Number(root.Files))}</td><td class=\"n\">{E(Fr.Size(root.Bytes))}</td></tr>");
        w.Write("</table></div>");

        var renamed = journal.ReadRenamed();
        if (renamed.Count > 0)
        {
            w.Write($"<h2>Fichiers renommés pour ne rien écraser</h2><p>Un autre fichier du même nom existait déjà sur le nouveau PC. Les deux ont été gardés.</p><details><summary>Voir la liste ({E(Fr.Files(renamed.Count))})</summary>");
            WriteRows(w, renamed.Count, ["Élément", "Nom d'origine", "Nouveau nom"], renamed.Select(r => new[] { Where(r.RootId), r.Path, LongPath.NameOf(r.Destination) }));
            w.Write("</details>");
        }

        if (skipped[false].Any())
        {
            w.Write("<h2>Ce qui a été laissé de côté, et pourquoi</h2>");
            WriteSkipped(w, skipped[false], Where);
        }

        if (details.NotChosen.Count > 0)
        {
            w.Write("<h2>Ce qui n'était pas coché</h2><p>Rien de tout cela n'a été copié. Ces éléments sont toujours sur l'ancien PC.</p><div class=\"cadre\"><table>");
            foreach (var item in details.NotChosen)
                w.Write($"<tr><td>{E(item.Label)}</td><td>{E(item.OriginalPath)}</td><td class=\"n\">{E(item.Files == 0 ? "" : Fr.Files(item.Files))}</td><td class=\"n\">{E(item.Files == 0 ? "" : Fr.Size(item.Bytes))}</td></tr>");
            w.Write("</table></div>");
        }

        if (details.Software.Count > 0)
        {
            w.Write("<h2>Logiciels</h2><div class=\"cadre\"><table>");
            foreach (var line in details.Software.OrderByDescending(l => l.NeedsAttention)) w.Write($"<tr><td>{E(line.Name)}</td><td>{E(line.Outcome)}</td></tr>");
            w.Write("</table></div>");
        }

        w.Write("<h2>Bon à savoir</h2><p>Windows, les programmes installés et leurs réglages internes ne sont jamais copiés : ils sont propres à chaque PC, et un programme copié ne marcherait pas. Les boîtes aux lettres gardées par un logiciel de messagerie et les parties enregistrées hors de vos dossiers personnels en font partie.</p><p>PC Switch n'a rien effacé ni modifié sur l'ancien PC. Avant de le vider ou de le donner, vérifiez que vous retrouvez bien l'essentiel sur le nouveau.</p></main></body></html>");
    }

    /// <summary>Éléments écartés dès l'analyse, regroupés par raison.</summary>
    private static void WriteSkipped(TextWriter w, IEnumerable<SkippedItem> skipped, Func<int, string> where)
    {
        foreach (var group in skipped.GroupBy(s => s.Reason).OrderBy(g => g.Key))
        {
            var items = group.ToList();
            w.Write($"<details{(Reasons.IsError(group.Key) || group.Key == Reason.OnlineOnly ? " open" : "")}><summary>{E(Title(group.Key))} ({E(Fr.Count(items.Count, "élément", "éléments"))})</summary><p class=\"doux\">{E(Reasons.Describe(group.Key))}</p>");
            WriteRows(w, items.Count, ["Élément", "Emplacement", "Taille"], items.Select(i => new[] { where(i.RootId), i.Path.Length == 0 ? "(tout l'élément)" : i.Path, i.IsDirectory ? "dossier" : Fr.Size(i.Size) }));
            w.Write("</details>");
        }
    }

    private static string Title(Reason reason) => reason switch
    {
        Reason.OnlineOnly => "Fichiers restés en ligne",
        Reason.AccessDenied => "Dossiers que Windows a refusé d'ouvrir",
        Reason.ReadError => "Dossiers illisibles",
        Reason.UnreadableName => "Noms abîmés",
        Reason.Locked => "Retenus par un programme ouvert",
        Reason.BrowserOnly => "Favoris protégés par leur navigateur",
        Reason.LinkNotFollowed => "Raccourcis internes de Windows",
        Reason.SystemFolder or Reason.SystemFile => reason == Reason.SystemFolder ? "Dossiers de Windows" : "Fichiers internes de Windows",
        Reason.InstalledProgram => "Programmes installés",
        Reason.ProgramSettings => "Réglages des programmes",
        Reason.Temporary => "Fichiers temporaires",
        Reason.Cache => "Données provisoires",
        Reason.RecycleBin => "Corbeille",
        Reason.NotChosen => "Dossiers non cochés",
        _ => "Autres",
    };

    private static void WriteFiles(TextWriter w, string? summary, bool open, long count, Action<Action<FailedFile>> visitAll, Func<int, string> where, bool withReason)
    {
        w.Write($"<details{(open ? " open" : "")}><summary>{E(summary ?? Fr.Files(count))}</summary>");
        bool plain = count > MaxRows;
        w.Write(plain ? "<pre>" : withReason ? "<table><tr><th>Fichier</th><th>Raison</th></tr>" : "<table>");
        visitAll(f =>
        {
            string path = where(f.RootId) + " \\ " + f.Path;
            if (plain) w.Write(withReason ? $"{E(path)}  ({E(Reasons.Describe(f.Reason))})\n" : E(path) + "\n");
            else w.Write(withReason ? $"<tr><td>{E(path)}</td><td>{E(Reasons.Describe(f.Reason))}{(f.Detail is null ? "" : $" <span class=\"doux\">({E(f.Detail)})</span>")}</td></tr>" : $"<tr><td>{E(path)}</td><td class=\"n\">{E(Fr.Size(f.Size))}</td></tr>");
        });
        w.Write(plain ? "</pre></details>" : "</table></details>");
    }

    private static void WriteRows(TextWriter w, int count, string[] headers, IEnumerable<string[]> rows)
    {
        if (count > MaxRows)
        {
            w.Write("<pre>");
            foreach (var row in rows) w.Write(E(string.Join("  |  ", row)) + "\n");
            w.Write("</pre>");
            return;
        }
        w.Write("<table><tr>" + string.Concat(headers.Select(h => $"<th>{E(h)}</th>")) + "</tr>");
        foreach (var row in rows) w.Write("<tr>" + string.Concat(row.Select(c => $"<td>{E(c)}</td>")) + "</tr>");
        w.Write("</table>");
    }

    public static IReadOnlyList<NotChosenItem> ReadNotChosen(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<NotChosenItem[]>(json) ?? [];
}
