using System.Collections.Concurrent;
using PcSwitch.Core.Software;

namespace PcSwitch.Tests;

/// <summary>Un winget de théâtre : il note ce qu'on lui demande et répond ce qu'on lui a dit. Rien n'est lancé.</summary>
public sealed class ScriptedCommands : ICommandRunner
{
    private int _running;

    public ConcurrentQueue<string> Calls { get; } = [];
    public bool Overlapped { get; private set; }

    /// <summary>Réponse à une lecture (« export », « list », « --version »).</summary>
    public Func<string, IReadOnlyList<string>, CommandResult> Answer { get; set; } = (_, _) => new CommandResult(0, "");

    /// <summary>Code rendu par une installation.</summary>
    public Func<IReadOnlyList<string>, Task<int>> Install { get; set; } = _ => Task.FromResult(0);

    public async Task<CommandResult> ReadAsync(string program, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _running) > 1) Overlapped = true;
        Calls.Enqueue(string.Join(' ', arguments));
        try
        {
            await Task.Delay(5, ct);
            return Answer(arguments[0], arguments);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    public async Task<int> WaitAsync(string program, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        Calls.Enqueue(string.Join(' ', arguments));
        return await Install(arguments).WaitAsync(ct);
    }
}

public class WingetTests : IDisposable
{
    private const string Export = """
        { "$schema": "https://aka.ms/winget-packages.schema.2.0.json", "CreationDate": "2026-12-25T10:00:00.000-00:00",
          "Sources": [
            { "Packages": [ { "PackageIdentifier": "7zip.7zip", "Version": "24.08" }, { "PackageIdentifier": "VideoLAN.VLC", "Version": "3.0.21" },
                            { "PackageIdentifier": "Microsoft.VCRedist.2015+.x64", "Version": "14.40" }, { "PackageIdentifier": "7ZIP.7zip" },
                            { "PackageIdentifier": "--evil" }, { "PackageIdentifier": "Outil Avec.Espace" }, { "Autre": 1 } ],
              "SourceDetails": { "Name": "winget", "Type": "Microsoft.PreIndexed.Package" } },
            { "Packages": [ { "PackageIdentifier": "9NBLGGH4NNS1" } ], "SourceDetails": { "Name": "msstore" } } ] }
        """;

    private const string List = "\r   - \r   \\ \r" + """
        Nom                                       ID                            Version  Disponible
        -------------------------------------------------------------------------------------------
        7-Zip 24.08 (x64)                         7zip.7zip                     24.08    25.01
        VLC media player                          VideoLAN.VLC                  3.0.21
        Outil VideoLAN.VLC étendu                 VideoLAN.VLC                  3.0.21
        Microsoft Visual C++ 2015-2022 (x64)      Microsoft.VCRedist.2015+.x64  14.40
        Inconnu                                   Autre.Chose                   1.0

        """;

    private readonly TestArea _area = new();
    private readonly ScriptedCommands _commands = new();

    private WingetClient Winget(bool present = true) => new(() => present ? @"C:\winget.exe" : null, _commands) { RetryAfter = TimeSpan.Zero };

    private string WorkFile => Path.Combine(_area.Root, "winget.json");

    private void AnswerNormally() => _commands.Answer = (verb, arguments) =>
    {
        if (verb == "export") File.WriteAllText(arguments[2], Export);
        return new CommandResult(0, verb switch { "list" => List, "--version" => "v1.30.320\r\n", _ => "" });
    };

    [Fact]
    public async Task Lit_les_logiciels_et_leurs_noms()
    {
        AnswerNormally();
        var packages = await Winget().ExportAsync(WorkFile, default);
        Assert.Equal(["7zip.7zip", "VideoLAN.VLC", "Microsoft.VCRedist.2015+.x64"], packages!.Select(p => p.Id));
        Assert.Equal("24.08", packages![0].Version);
        Assert.False(File.Exists(WorkFile)); // Fichier de travail effacé.

        var names = await Winget().ReadNamesAsync(packages, default);
        Assert.Equal(["7-Zip 24.08 (x64)"], names["7zip.7zip"]);
        Assert.Equal(["VLC media player", "Outil VideoLAN.VLC étendu"], names["VideoLAN.VLC"]);
        Assert.Empty(names["Autre.Chose"]);
        Assert.All(_commands.Calls, c => Assert.EndsWith("--disable-interactivity", c));
    }

    [Fact]
    public async Task Une_lecture_ratee_est_retentee_une_fois()
    {
        AnswerNormally();
        var normal = _commands.Answer;
        int attempts = 0;
        _commands.Answer = (verb, arguments) => ++attempts == 1 ? new CommandResult(unchecked((int)0x8A15000F), "") : normal(verb, arguments);
        Assert.Equal(3, (await Winget().ExportAsync(WorkFile, default))!.Count);
        Assert.Equal(2, attempts);

        _commands.Answer = (_, _) => throw new TimeoutException();
        Assert.Null(await Winget().ExportAsync(WorkFile, default));
        Assert.Null(await Winget(present: false).ExportAsync(WorkFile, default));
        Assert.False(await Winget(present: false).IsAvailableAsync(default));
    }

    [Fact]
    public async Task Un_winget_ancien_est_interroge_plus_simplement()
    {
        AnswerNormally();
        var normal = _commands.Answer;
        _commands.Answer = (verb, arguments) => arguments.Contains("--disable-interactivity") ? new CommandResult(WingetCodes.InvalidArguments, "") : normal(verb, arguments);
        Assert.Equal(3, (await Winget().ExportAsync(WorkFile, default))!.Count);

        _commands.Install = arguments => Task.FromResult(arguments.Contains("--no-upgrade") ? WingetCodes.InvalidArguments : 0);
        Assert.Equal(InstallOutcome.Installed, (await Winget().InstallAsync("7zip.7zip", default)).Outcome);
    }

    [Fact]
    public async Task Jamais_deux_commandes_en_meme_temps()
    {
        AnswerNormally();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => Winget().ExportAsync(Path.Combine(_area.Root, $"{i}.json"), default))));
        Assert.False(_commands.Overlapped);
        Assert.Equal(8, _commands.Calls.Count);
    }

    [Fact]
    public async Task Installe_exactement_ce_qui_est_demande()
    {
        Assert.Equal(InstallOutcome.Installed, (await Winget().InstallAsync("VideoLAN.VLC", default)).Outcome);
        Assert.Equal("install --id VideoLAN.VLC --exact --source winget --silent --accept-package-agreements --accept-source-agreements --disable-interactivity --no-upgrade", Assert.Single(_commands.Calls));
        // Un identifiant qui ressemble à une option n'atteint jamais la commande.
        Assert.Equal(InstallOutcome.NotFound, (await Winget().InstallAsync("--manifest", default)).Outcome);
        Assert.Single(_commands.Calls);
    }

    [Fact]
    public async Task Ne_plus_attendre_n_arrete_pas_l_installation()
    {
        var installation = new TaskCompletionSource<int>();
        var started = new TaskCompletionSource();
        _commands.Install = _ =>
        {
            started.SetResult();
            return installation.Task;
        };
        using var patience = new CancellationTokenSource();
        var waiting = Winget().InstallAsync("VideoLAN.VLC", patience.Token);
        await started.Task;

        // Un autre logiciel attend son tour : renoncer à lui n'est pas une erreur, et rien ne démarre.
        using var other = new CancellationTokenSource();
        var next = Winget().InstallAsync("Mozilla.Firefox", other.Token);
        other.Cancel();
        Assert.Equal(InstallOutcome.Cancelled, (await next).Outcome);

        patience.Cancel();
        Assert.Equal(InstallOutcome.LeftRunning, (await waiting).Outcome);
        Assert.False(installation.Task.IsCompleted);
    }

    [Theory]
    [InlineData(0, InstallOutcome.Installed)]
    [InlineData(0x8A150061, InstallOutcome.AlreadyInstalled)]
    [InlineData(0x8A15002B, InstallOutcome.AlreadyInstalled)]
    [InlineData(0x8A150109, InstallOutcome.InstalledNeedsRestart)]
    [InlineData(0x8A15010A, InstallOutcome.NeedsRestartFirst)]
    [InlineData(0x8A15010C, InstallOutcome.Refused)]
    [InlineData(0x800704C7, InstallOutcome.Refused)]
    [InlineData(0x8A150014, InstallOutcome.NotFound)]
    [InlineData(0x80072EE7, InstallOutcome.NoInternet)]
    [InlineData(0x8A150103, InstallOutcome.InUse)]
    [InlineData(0x8A150102, InstallOutcome.Busy)]
    [InlineData(0x8A150105, InstallOutcome.DiskFull)]
    [InlineData(0x8A15010F, InstallOutcome.Blocked)]
    [InlineData(0x8A150011, InstallOutcome.Failed)]
    [InlineData(1, InstallOutcome.Failed)]
    public void Codes_traduits(uint code, InstallOutcome expected)
    {
        var result = WingetCodes.Read(unchecked((int)code));
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(expected is InstallOutcome.Installed or InstallOutcome.AlreadyInstalled or InstallOutcome.InstalledNeedsRestart, result.IsSuccess);
    }

    [Fact]
    public async Task Une_vraie_commande_trop_longue_est_arretee()
    {
        var runner = new ProcessRunner();
        string shell = Environment.GetEnvironmentVariable("ComSpec")!;
        var answer = await runner.ReadAsync(shell, ["/d", "/c", "echo bonjour& exit /b 3"], TimeSpan.FromSeconds(20), default);
        Assert.Equal((3, "bonjour"), (answer.Code, answer.Output.Trim()));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => runner.ReadAsync(shell, ["/d", "/c", "ping -n 30 127.0.0.1 >nul"], TimeSpan.FromSeconds(0.5), default));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(5, await runner.WaitAsync(shell, ["/d", "/c", "exit /b 5"], default));
    }

    public void Dispose() => _area.Dispose();
}

public class SoftwareListTests : IDisposable
{
    private readonly TestArea _area = new();

    private static ILookup<string, string> Names(params (string Id, string Name)[] names) => names.ToLookup(n => n.Id, n => n.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly UninstallEntry[] Programs =
    [
        new("7-Zip", "7-Zip 24.08 (x64)") { Publisher = "Igor Pavlov", Version = "24.08" },
        new("Compta", "Compta Facile 2019") { Publisher = "Petite Société", Version = "19.2" },
        new("Compta32", "Compta Facile 2019 (x86)"),
        new("Steam App 10", "Un jeu"),
        new("{1}", "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.40"),
        new("{2}", "Microsoft .NET Runtime - 8.0.4 (x64)"),
        new("{3}", "NVIDIA Pilote graphique 560.94") { Publisher = "NVIDIA Corporation" },
        new("{4}", "Intel(R) Chipset Device Software") { Publisher = "Intel(R) Corporation" },
        new("{5}", "Pilote de l'imprimante Dupont") { Publisher = "Dupont" },
        new("{6}", "Composant caché") { IsHidden = true },
        new("{7}", "Mise à jour d'un logiciel") { IsPart = true },
        new("{8}", null),
        new("web", "Site en application") { Publisher = @"Google\Chrome" },
    ];

    [Fact]
    public void Separe_ce_qui_s_installe_seul_du_reste_sans_doublon()
    {
        var list = PcSoftware.Combine(
            [new WingetPackage("7zip.7zip", "24.08"), new WingetPackage("Microsoft.VCRedist.2015+.x64", "14"), new WingetPackage("Editeur.Mon.Outil", null)],
            Names(("7zip.7zip", "7-Zip 24.08 (x64)"), ("Microsoft.VCRedist.2015+.x64", "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.40")),
            Programs,
            [
                new StoreApp("Notes jolies", "Petit.NotesJolies_0123456789abc"), new StoreApp("Calculatrice", "Microsoft.WindowsCalculator_8wekyb3d8bbwe"),
                new StoreApp("Compta Facile 2019", "Petite.Compta_0123456789abc"), new StoreApp("Un site", "unsite.fr-1234_pd8mbgmqs65xy"),
            ]);

        Assert.True(list.IsAutomatic);
        Assert.Equal([("7-Zip 24.08 (x64)", "7zip.7zip", "Igor Pavlov"), ("Mon Outil", "Editeur.Mon.Outil", null)],
            list.Entries.Where(e => e.WingetId is not null).Select(e => (e.Name, e.WingetId!, e.Publisher)));
        Assert.Equal(["Compta Facile 2019", "Pilote de l'imprimante Dupont", "Notes jolies", "Un site"], list.Entries.Where(e => e.WingetId is null).Select(e => e.Name));
        Assert.Equal("Petit.NotesJolies_0123456789abc", list.Entries.Single(e => e.Name == "Notes jolies").StoreFamily);
        Assert.Null(list.Entries.Single(e => e.Name == "Un site").StoreFamily); // Pas de page dans le Store.
    }

    [Fact]
    public async Task Sans_winget_tout_est_a_la_main_et_rien_n_est_perdu()
    {
        var software = new PcSoftware(_area.Root, new WingetClient(() => null, new ScriptedCommands())) { Programs = () => Programs, Apps = () => [] };
        var list = await software.ListAsync(default);
        Assert.False(list.IsAutomatic);
        Assert.Equal(["7-Zip 24.08 (x64)", "Compta Facile 2019", "Pilote de l'imprimante Dupont"], list.Entries.Select(e => e.Name));
        Assert.All(list.Entries, e => Assert.Null(e.WingetId));

        string file = Path.Combine(_area.Root, "liste.html");
        SoftwareListFile.Write(file, new SoftwareList([.. list.Entries, new SoftwareEntry("<script>", null, null, "A.B")], false), new DateTime(2026, 12, 25));
        string html = File.ReadAllText(file);
        Assert.Contains("Compta Facile 2019", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("http", html);
    }

    [Fact]
    public async Task Winget_trop_lent_la_liste_est_dressee_sans_lui()
    {
        var commands = new ScriptedCommands { Answer = (_, _) => { Thread.Sleep(400); return new CommandResult(1, ""); } };
        var software = new PcSoftware(_area.Root, new WingetClient(() => "winget", commands) { RetryAfter = TimeSpan.FromMinutes(1) }) { Programs = () => Programs, Apps = () => [], Patience = TimeSpan.FromMilliseconds(600) };
        var list = await software.ListAsync(default);
        Assert.False(list.IsAutomatic);
        Assert.Equal(3, list.Entries.Count);
    }

    [Theory]
    [InlineData("7-Zip 24.08 (x64)", "7-Zip 23.01", true)]
    [InlineData("VLC media player", "VLC media player 3.0.21", true)]
    [InlineData("Office 2019", "Office 2021", false)]
    [InlineData("Outil 64-bit", "Outil (32 bits)", true)]
    [InlineData("3.14", "3.14", true)]
    [InlineData("Paint", "Paint 3D", false)]
    public void Memes_logiciels(string a, string b, bool same) => Assert.Equal(same, SoftwareNames.Key(a) == SoftwareNames.Key(b));

    [Fact]
    public void Ce_qui_vient_de_l_autre_PC_est_controle()
    {
        var clean = SoftwareNames.Clean(
        [
            new SoftwareEntry("Nom\u202Egpj.exe\n", " ", new string('9', 500), "--source evil") { StoreFamily = "pas une famille!" },
            new SoftwareEntry("", null, null, "Bon.Identifiant") { StoreFamily = "Petit.NotesJolies_0123456789abc" },
            null!,
        ]);
        Assert.Equal(2, clean.Count);
        Assert.Equal(("Nomgpj.exe", null, 150, null, null), (clean[0].Name, clean[0].Publisher, clean[0].Version!.Length, clean[0].WingetId, clean[0].StoreFamily));
        Assert.Equal(("Logiciel sans nom", "Bon.Identifiant", "Petit.NotesJolies_0123456789abc"), (clean[1].Name, clean[1].WingetId, clean[1].StoreFamily));
        Assert.Empty(SoftwareNames.Clean(null));
        Assert.Equal(SoftwareNames.MaxEntries, SoftwareNames.Clean([.. Enumerable.Repeat(new SoftwareEntry("a", null, null, null), SoftwareNames.MaxEntries + 5)]).Count);
    }

    [Fact]
    public void Reconnait_ce_qui_est_deja_installe()
    {
        var installed = new InstalledSoftware(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "VideoLAN.VLC" }, new HashSet<string> { SoftwareNames.Key("Compta Facile 2019") }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Petit.NotesJolies_0123456789abc" });
        Assert.True(installed.Has(new SoftwareEntry("VLC", null, null, "videolan.vlc")));
        Assert.True(installed.Has(new SoftwareEntry("Compta Facile 2019 (x64)", null, null, null)));
        Assert.True(installed.Has(new SoftwareEntry("Notes", null, null, null) { StoreFamily = "petit.notesjolies_0123456789abc" }));
        Assert.False(installed.Has(new SoftwareEntry("Autre", null, null, "Autre.Autre")));
    }

    public void Dispose() => _area.Dispose();
}
