using System.Net;
using System.Text;
using PcSwitch.Core.Report;

namespace PcSwitch.Core.Software;

/// <summary>La liste des logiciels de l'ancien PC, à garder : une page lisible sans Internet.</summary>
public static class SoftwareListFile
{
    public static void Write(string file, SoftwareList list, DateTime when)
    {
        using var w = new StreamWriter(file, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        w.Write($"""
            <!DOCTYPE html>
            <html lang="fr"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Logiciels de l'ancien PC</title><style>{HtmlReport.Style}</style></head><body><main>
            <h1>Logiciels de l'ancien PC</h1>
            <p class="doux">Liste dressée le {E(Fr.Date(when))}. Les programmes ne se copient pas d'un PC à l'autre : ils se réinstallent.</p>
            """);
        Table("PC Switch peut les réinstaller", "Sur le nouveau PC, à la fin du transfert, vous choisissez ceux que vous voulez.", list.Entries.Where(e => e.WingetId is not null));
        Table("À réinstaller vous-même", list.IsAutomatic
            ? "Téléchargez chacun d'eux depuis le site officiel de son éditeur ou depuis le Microsoft Store. Pour un logiciel payant, retrouvez votre compte ou votre clé d'activation avant de vider l'ancien PC."
            : "Le programme d'installation de Windows n'a pas répondu sur l'ancien PC : tout est donc à réinstaller vous-même, depuis le site officiel de chaque éditeur ou depuis le Microsoft Store.", list.Entries.Where(e => e.WingetId is null));
        w.Write("<h2>Ce qui n'est pas dans la liste</h2><p>Les pilotes, les mises à jour et les composants de Windows : le nouveau PC a déjà les siens, et chaque logiciel installe ce dont il a besoin.</p></main></body></html>");

        void Table(string title, string text, IEnumerable<SoftwareEntry> entries)
        {
            var sorted = entries.OrderBy(e => e.Name, StringComparer.Create(Fr.Culture, ignoreCase: true)).ToList();
            if (sorted.Count == 0) return;
            w.Write($"<h2>{E(title)} ({Fr.Number(sorted.Count)})</h2><p>{E(text)}</p><div class=\"cadre\"><table><tr><th>Logiciel</th><th>Éditeur</th><th>Version</th></tr>");
            foreach (var entry in sorted) w.Write($"<tr><td>{E(entry.Name)}</td><td>{E(entry.Publisher)}</td><td>{E(entry.Version)}</td></tr>");
            w.Write("</table></div>");
        }
    }

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");
}
