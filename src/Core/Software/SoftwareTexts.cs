using PcSwitch.Core.Report;

namespace PcSwitch.Core.Software;

/// <summary>Le résultat d'une installation, dit simplement : à l'écran comme dans le rapport.</summary>
public static class SoftwareTexts
{
    public static string Describe(InstallResult? result) => result?.Outcome switch
    {
        null => "",
        InstallOutcome.Installed => "Installé",
        InstallOutcome.AlreadyInstalled => "Déjà installé",
        InstallOutcome.InstalledNeedsRestart => "Installé, après un redémarrage de Windows",
        InstallOutcome.Refused => "Installation refusée ou fermée",
        InstallOutcome.NotFound => "Introuvable, à installer vous-même",
        InstallOutcome.NoInternet => "Pas de connexion à Internet",
        InstallOutcome.InUse => "Ouvert en ce moment : fermez-le, puis réessayez",
        InstallOutcome.Busy => "Windows installe déjà autre chose : réessayez dans un moment",
        InstallOutcome.DiskFull => "Plus assez de place sur ce PC",
        InstallOutcome.Blocked => "Interdit par les réglages de ce PC",
        InstallOutcome.NeedsRestartFirst => "Redémarrez Windows, puis réessayez",
        InstallOutcome.LeftRunning => "Installation laissée en cours",
        InstallOutcome.Cancelled => "Pas installé",
        _ => "Échec, à installer vous-même",
    };

    /// <param name="result">Null si rien n'a été tenté.</param>
    public static SoftwareLine Line(SoftwareEntry software, InstallResult? result) => new(software.Name,
        result is null ? software.WingetId is null ? "À installer vous-même" : "Pas installé par PC Switch"
            : Describe(result) + (result.IsSuccess || result.Code is null ? "" : $" ({result.Code})"),
        result is not { IsSuccess: true });
}
