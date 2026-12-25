using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Report;

/// <summary>Une chose qu'il reste à faire sur le nouveau PC, expliquée simplement.</summary>
public sealed record NextStep(RootKind Kind, string Title, string Text)
{
    /// <summary>Ce que lit un lecteur d'écran en arrivant sur la ligne.</summary>
    public override string ToString() => $"{Title}. {Text}";
}

/// <summary>Ce que PC Switch ne peut pas faire à la place de l'utilisateur : affiché à la fin et écrit dans le rapport.</summary>
public static class NextSteps
{
    /// <param name="steamLibraries">Bibliothèques que le Steam de ce PC connaît déjà.</param>
    /// <param name="softwareLeft">Nombre de logiciels encore à installer.</param>
    /// <param name="wallpaperApplied">Faux si l'image est arrivée mais que Windows a refusé de l'afficher.</param>
    public static IReadOnlyList<NextStep> Read(TransferJournal journal, IReadOnlyList<string> steamLibraries, int softwareLeft, bool wallpaperApplied)
    {
        var places = journal.ReadDestinations();
        var here = journal.ReadArrivedRoots();
        var arrived = journal.ReadRoots().Where(r => places.ContainsKey(r.Id) && here.Contains(r.Id)).ToLookup(r => r.Kind);
        string? Where(RootKind kind) => arrived[kind].FirstOrDefault() is { } root ? LongPath.Strip(places[root.Id]) : null;
        var steps = new List<NextStep>();

        if (Where(RootKind.Bookmarks) is { } bookmarks)
        {
            steps.Add(new NextStep(RootKind.Bookmarks, "Remettre vos favoris",
                $"Ils sont dans « {bookmarks} », avec un fichier par navigateur. Dans Chrome ou Edge, ouvrez le menu, puis « Favoris », choisissez d'importer un fichier HTML et prenez celui-là. Dans Firefox, ouvrez « Marque-pages », « Gérer les marque-pages », puis « Importation et sauvegarde »."));
            steps.Add(new NextStep(RootKind.Folder, "Retrouver vos mots de passe",
                "Windows les verrouille sur l'ancien PC, ils ne se copient donc pas. Sur l'ancien PC, connectez votre navigateur à votre compte et activez la synchronisation. Connectez-vous ensuite ici avec le même compte : ils reviendront tout seuls."));
        }

        var complete = arrived[RootKind.SteamGame].Any() ? journal.ReadCompleteGames() : new HashSet<int>();
        var games = arrived[RootKind.SteamGame].Where(r => complete.Contains(r.Id)).Select(r => LongPath.Strip(places[r.Id])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (games.Count > 0)
        {
            const string repair = "Si l'un d'eux ne démarre pas, cliquez dessus avec le bouton droit, puis « Propriétés », « Fichiers installés » et « Vérifier l'intégrité » : Steam ne retéléchargera que ce qui manque.";
            string[] unknown = [.. games.Where(g => !steamLibraries.Contains(g, StringComparer.OrdinalIgnoreCase)).Select(g => Path.GetPathRoot(g)![..2]).Distinct()];
            steps.Add(new NextStep(RootKind.SteamGame, "Retrouver vos jeux Steam", unknown.Length == 0
                ? "Ouvrez Steam et connectez-vous : vos jeux y sont déjà installés. " + repair
                : $"Ouvrez Steam et connectez-vous. Dans « Paramètres », puis « Stockage », ajoutez le disque {Fr.List(unknown)} : vos jeux apparaîtront, déjà installés. " + repair));
        }
        if (arrived[RootKind.SteamGame].Count(r => !complete.Contains(r.Id)) is > 0 and var started)
            steps.Add(new NextStep(RootKind.SteamGame, "Finir vos jeux Steam",
                $"{Fr.Count(started, "jeu n'est copié qu'en partie", "jeux ne sont copiés qu'en partie")}. Dans Steam, cliquez sur « Installer » : ce qui est déjà là sera reconnu, et seul le reste sera téléchargé."));
        if (Where(RootKind.SteamData) is { } data)
            steps.Add(new NextStep(RootKind.SteamData, "Vos captures et sauvegardes Steam", $"Elles sont dans « {data} ». La plupart des sauvegardes reviennent d'elles-mêmes quand vous vous connectez à Steam."));

        if (softwareLeft > 0)
            steps.Add(new NextStep(RootKind.Software, "Installer le reste de vos logiciels",
                $"{Fr.Count(softwareLeft, "logiciel n'est pas installé", "logiciels ne sont pas installés")} sur ce PC. " + (Where(RootKind.Software) is { } list ? $"La liste complète est dans « {list} »." : "La liste est dans le rapport.")));

        if (!wallpaperApplied && Where(RootKind.Wallpaper) is { } image)
            steps.Add(new NextStep(RootKind.Wallpaper, "Remettre votre fond d'écran", $"L'image est dans « {image} ». Cliquez dessus avec le bouton droit, puis choisissez « Définir comme arrière-plan du Bureau »."));
        return steps;
    }
}
