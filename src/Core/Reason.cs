namespace PcSwitch.Core;

/// <summary>Pourquoi un fichier n'a pas été copié (ou pas copié normalement).</summary>
public enum Reason
{
    None = 0,

    // Erreurs : le fichier aurait dû être copié.
    Locked = 1,
    AccessDenied = 2,
    Vanished = 3,
    KeepsChanging = 4,
    ReadError = 5,
    HashMismatch = 6,
    UnsafePath = 7,
    WriteError = 8,
    BlockedByAntivirus = 9,
    NotInList = 10,
    SourceDiskMissing = 11,
    UnreadableName = 12,
    BrowserOnly = 13,

    // Non copié volontairement.
    OnlineOnly = 20,
    LinkNotFollowed = 21,
    SystemFolder = 22,
    SystemFile = 23,
    InstalledProgram = 24,
    ProgramSettings = 25,
    Temporary = 26,
    Cache = 27,
    RecycleBin = 28,
    CoveredElsewhere = 29,
    NotChosen = 30,
}

public static class Reasons
{
    /// <summary>Vrai si l'utilisateur doit s'en préoccuper (fichier attendu mais absent).</summary>
    public static bool IsError(Reason reason) => (int)reason is > 0 and < 20;

    /// <summary>Texte affiché à l'utilisateur, sans jargon.</summary>
    public static string Describe(Reason reason) => reason switch
    {
        Reason.None => "",
        Reason.Locked => "Utilisé par un programme ouvert sur l'ancien PC. Fermez ce programme puis réessayez.",
        Reason.AccessDenied => "Windows refuse d'ouvrir cet élément sur l'ancien PC.",
        Reason.Vanished => "Supprimé, renommé ou déplacé sur l'ancien PC pendant le transfert.",
        Reason.KeepsChanging => "Modifié sans arrêt pendant la copie par un programme ouvert sur l'ancien PC.",
        Reason.ReadError => "Lecture impossible : le disque de l'ancien PC a peut-être un défaut à cet endroit.",
        Reason.HashMismatch => "La copie ne correspondait pas à l'original après plusieurs essais. Elle a été supprimée.",
        Reason.UnsafePath => "Nom ou emplacement refusé par sécurité.",
        Reason.WriteError => "Écriture impossible sur le nouveau PC.",
        Reason.BlockedByAntivirus => "Bloqué par l'antivirus.",
        Reason.NotInList => "Ne fait pas partie des éléments choisis.",
        Reason.SourceDiskMissing => "Le disque qui contient ce fichier n'est plus branché à l'ancien PC. Rebranchez-le puis réessayez.",
        Reason.UnreadableName => "Nom abîmé (caractères invalides). Renommez-le sur l'ancien PC, puis relancez un transfert.",
        Reason.BrowserOnly => "Seul le navigateur peut lire ces favoris. Sur l'ancien PC, activez sa synchronisation ou exportez-les depuis son menu.",
        Reason.OnlineOnly => "En ligne uniquement : ce fichier n'est pas sur l'ancien PC, il est resté dans le cloud (OneDrive ou autre).",
        Reason.LinkNotFollowed => "Raccourci interne de Windows vers un autre dossier. Son contenu est copié à son vrai emplacement s'il fait partie de vos choix.",
        Reason.SystemFolder => "Dossier de Windows, propre à chaque PC.",
        Reason.SystemFile => "Fichier interne de Windows, propre à chaque PC.",
        Reason.InstalledProgram => "Programmes installés : ils doivent être réinstallés, pas copiés.",
        Reason.ProgramSettings => "Réglages internes des programmes, propres à chaque PC.",
        Reason.Temporary => "Fichier temporaire, sans utilité une fois copié.",
        Reason.Cache => "Données provisoires, recréées automatiquement.",
        Reason.RecycleBin => "Corbeille.",
        Reason.CoveredElsewhere => "Copié avec un autre élément de la liste.",
        Reason.NotChosen => "Ce n'était pas coché.",
        _ => "Raison inconnue.",
    };
}
