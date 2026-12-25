using System.ComponentModel;
using System.Text.Json;

namespace PcSwitch.Core.Software;

public sealed record WingetPackage(string Id, string? Version);

/// <summary>Réponses de winget (codes documentés par Microsoft), traduites pour l'utilisateur.</summary>
public static class WingetCodes
{
    public const int InvalidArguments = unchecked((int)0x8A150002);

    public static InstallResult Read(int code) => code == 0
        ? new InstallResult(InstallOutcome.Installed)
        : new InstallResult(unchecked((uint)code) switch
        {
            // Déjà là : même version, version plus récente, ou aucune mise à jour à faire.
            0x8A150061 or 0x8A15010D or 0x8A15010E or 0x8A15002B => InstallOutcome.AlreadyInstalled,
            0x8A150109 or 0x8A15010B or 3010 or 1641 => InstallOutcome.InstalledNeedsRestart,
            0x8A15010A => InstallOutcome.NeedsRestartFirst,
            0x8A15010C or 0x8A150005 or 0x800704C7 or 1602 or 1223 => InstallOutcome.Refused,
            0x8A150014 or 0x8A150010 or 0x8A150113 => InstallOutcome.NotFound,
            0x8A150107 or 0x80072EE7 or 0x80072EFD or 0x80072EE2 or 0x80072EFE => InstallOutcome.NoInternet,
            0x8A150101 or 0x8A150103 or 0x8A150111 => InstallOutcome.InUse,
            0x8A150102 or 1618 => InstallOutcome.Busy,
            0x8A150105 or 0x80070070 => InstallOutcome.DiskFull,
            0x8A15003A or 0x8A15010F => InstallOutcome.Blocked,
            _ => InstallOutcome.Failed,
        }, "0x" + code.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>
/// Le programme d'installation de Windows (winget), interrogé en ligne de commande. Une seule commande à la fois :
/// deux lectures en même temps se gênent. Une lecture ratée est retentée une fois.
/// </summary>
public sealed class WingetClient(Func<string?> findProgram, ICommandRunner runner)
{
    private const string Source = "winget";
    private static readonly SemaphoreSlim OneAtATime = new(1);

    /// <summary>Une lecture prend normalement moins de 15 secondes.</summary>
    public TimeSpan ReadLimit { get; init; } = TimeSpan.FromSeconds(75);
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>L'emplacement officiel de winget, et lui seul : un programme du même nom placé ailleurs n'est jamais lancé.</summary>
    public static string? FindProgram()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        return File.Exists(path) ? path : null;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct) => await ReadAsync(["--version"], ct, plain: true).ConfigureAwait(false) is { } answer && answer.TrimStart().StartsWith('v');

    /// <summary>Logiciels de ce PC que winget sait réinstaller, ou null s'il ne répond pas.</summary>
    /// <param name="file">Fichier de travail où winget écrit sa liste ; effacé ensuite.</param>
    public async Task<IReadOnlyList<WingetPackage>?> ExportAsync(string file, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Delete(file);
            if (await ReadAsync(["export", "-o", file, "--source", Source, "--include-versions"], ct).ConfigureAwait(false) is null || !File.Exists(file)) return null;
            return ParseExport(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Write("Liste de winget", e);
            return null;
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("Fichier de travail de winget", e);
            }
        }
    }

    public static IReadOnlyList<WingetPackage> ParseExport(string json)
    {
        var found = new Dictionary<string, WingetPackage>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("Sources", out var sources) || sources.ValueKind != JsonValueKind.Array) return [];
        foreach (var source in sources.EnumerateArray())
        {
            if (source.TryGetProperty("SourceDetails", out var details) && Text(details, "Name") is { } name && !name.Equals(Source, StringComparison.OrdinalIgnoreCase)) continue;
            if (!source.TryGetProperty("Packages", out var packages) || packages.ValueKind != JsonValueKind.Array) continue;
            foreach (var package in packages.EnumerateArray())
                if (Text(package, "PackageIdentifier") is { } id && SoftwareNames.IsWingetId(id)) found.TryAdd(id, new WingetPackage(id, Text(package, "Version")));
        }
        return [.. found.Values];

        static string? Text(JsonElement parent, string property) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>Noms affichés par Windows pour ces logiciels : l'export ne donne que des identifiants.</summary>
    public async Task<ILookup<string, string>> ReadNamesAsync(IReadOnlyList<WingetPackage> packages, CancellationToken ct) =>
        ParseNames(await ReadAsync(["list", "--source", Source], ct).ConfigureAwait(false) ?? "", packages.Select(p => p.Id));

    /// <summary>
    /// Chaque ligne du tableau est « nom, identifiant, version… ». On y cherche un identifiant déjà connu : les titres des colonnes
    /// changent avec la langue et leur largeur avec le contenu, mais pas lui.
    /// </summary>
    public static ILookup<string, string> ParseNames(string table, IEnumerable<string> ids)
    {
        var known = ids.ToDictionary(id => id, StringComparer.OrdinalIgnoreCase);
        var names = new List<(string Id, string Name)>();
        foreach (string line in table.Split('\n'))
        {
            string text = line[(line.LastIndexOf('\r', Math.Max(0, line.TrimEnd('\r').Length - 1)) + 1)..].TrimEnd('\r');
            // Le nom peut contenir des espaces, l'identifiant jamais : on part de la fin.
            for (int end = text.Length; end > 0;)
            {
                int start = text.LastIndexOf(' ', end - 1) + 1;
                if (start > 0 && start < end && known.TryGetValue(text[start..end], out string? id) && text[..start].Trim() is { Length: > 0 } name)
                {
                    names.Add((id, name));
                    break;
                }
                end = start - 1;
            }
        }
        return names.Distinct().ToLookup(n => n.Id, n => n.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Installe la dernière version depuis la source officielle. Une installation commencée va toujours à son terme,
    /// même si l'on n'attend plus la réponse.
    /// </summary>
    public async Task<InstallResult> InstallAsync(string id, CancellationToken ct)
    {
        if (findProgram() is not { } program || !SoftwareNames.IsWingetId(id)) return new InstallResult(InstallOutcome.NotFound);
        string[] arguments = ["install", "--id", id, "--exact", "--source", Source, "--silent", "--accept-package-agreements", "--accept-source-agreements"];
        try
        {
            await OneAtATime.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(InstallOutcome.Cancelled); // winget était occupé : rien n'a commencé.
        }
        try
        {
            int code = await runner.WaitAsync(program, [.. arguments, "--disable-interactivity", "--no-upgrade"], ct).ConfigureAwait(false);
            // Un winget ancien ne connaît pas les deux dernières options.
            if (code == WingetCodes.InvalidArguments) code = await runner.WaitAsync(program, arguments, ct).ConfigureAwait(false);
            Log.Write($"Installation de {id} : 0x{code:X8}");
            return WingetCodes.Read(code);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(InstallOutcome.LeftRunning);
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            Log.Write("Installation de " + id, e);
            return new InstallResult(InstallOutcome.Failed);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private async Task<string?> ReadAsync(IReadOnlyList<string> arguments, CancellationToken ct, bool plain = false)
    {
        if (findProgram() is not { } program) return null;
        await OneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var answer = await runner.ReadAsync(program, plain ? arguments : [.. arguments, "--disable-interactivity"], ReadLimit, ct).ConfigureAwait(false);
                    if (answer.Code == WingetCodes.InvalidArguments && !plain) answer = await runner.ReadAsync(program, arguments, ReadLimit, ct).ConfigureAwait(false);
                    if (answer.Code == 0) return answer.Output;
                    Log.Write($"winget {arguments[0]} : 0x{answer.Code:X8} (essai {attempt})");
                }
                catch (Exception e) when (e is TimeoutException or Win32Exception or IOException or InvalidOperationException)
                {
                    Log.Write("winget " + arguments[0], e);
                }
                if (attempt == 2) return null;
                await Task.Delay(RetryAfter, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            OneAtATime.Release();
        }
    }
}
