using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Platform;

/// <summary>Fichiers de travail de PC Switch, rangés dans un dossier à lui et effacés à la fin du transfert.</summary>
public sealed record SessionFiles(string Folder)
{
    /// <summary>Association avec l'autre PC, chiffrée par Windows.</summary>
    public string Association => Path.Combine(Folder, "association.bin");

    /// <summary>Ancien PC : liste des fichiers trouvés.</summary>
    public string Manifest => Path.Combine(Folder, "liste.db");

    /// <summary>Nouveau PC : état de chaque fichier.</summary>
    public string Journal => Path.Combine(Folder, "journal.db");

    /// <summary>Ancien PC : favoris, fond d'écran et liste des logiciels préparés pour l'envoi.</summary>
    public string Extras => Path.Combine(Folder, "Extras");

    public string TechnicalLog => Path.Combine(Folder, "technique.log");

    /// <summary>
    /// Efface tout. Un fichier retenu un instant par un antivirus est réessayé ; au pire il reste là sans empêcher
    /// l'utilisateur de terminer, et sera effacé au transfert suivant.
    /// </summary>
    public void DeleteAll()
    {
        Clear(() => ProtectedFile.Delete(Association));
        Clear(() => SourceManifest.Delete(Manifest));
        Clear(() => TransferJournal.Delete(Journal));
        Clear(() =>
        {
            if (Directory.Exists(Extras)) Directory.Delete(Extras, recursive: true);
        });
    }

    private static void Clear(Action delete)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                delete();
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 10)
                {
                    Log.Write("Fichier de travail impossible à effacer", e);
                    return;
                }
                Thread.Sleep(20 * attempt);
            }
        }
    }
}
