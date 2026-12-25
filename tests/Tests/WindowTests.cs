using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using PcSwitch.App;
using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.Tests;

/// <summary>La vraie fenêtre, hors de l'écran, fermée par sa croix à tous les moments.</summary>
public sealed class WindowTests
{
    private static readonly ConcurrentQueue<string> Failures = new();
    private static readonly Lazy<App.App> Program = new(StartProgram);
    private static Dispatcher Thread => Program.Value.Dispatcher;

    /// <summary>Windows n'admet qu'une application WPF par processus : elle sert à tous les essais de cette classe.</summary>
    private static App.App StartProgram()
    {
        var ready = new TaskCompletionSource<App.App>();
        var thread = new Thread(() =>
        {
            var app = new App.App { Tell = Failures.Enqueue };
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown; // La première fenêtre fermée n'arrête pas les essais suivants.
            app.Startup += (_, _) => ready.SetResult(app);
            app.Run();
        }) { IsBackground = true, Name = "Fenêtres" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }

    /// <summary>Une fenêtre sur ce PC. Rend de quoi cliquer sur sa croix, et de quoi savoir si elle est fermée.</summary>
    private static (Action Cross, Func<bool> IsClosed) Show(AppPc pc)
    {
        bool closed = false;
        MainWindow? window = null;
        pc.Ui.Run(() =>
        {
            window = new MainWindow(pc.Main, new Themes(Program.Value.Resources)) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
            window.Closed += (_, _) => closed = true;
            window.Show();
        });
        return (() => pc.Ui.Run(() => SendMessage(new WindowInteropHelper(window!).Handle, SystemCommand, Close, 0)), () => Volatile.Read(ref closed));
    }

    // Un clic sur la croix est transmis directement à la fenêtre. Déposé dans la file d'attente, comme le fait SystemCommands,
    // le même message est parfois jeté par Windows quand WPF attend un de ses verrous.
    private const uint SystemCommand = 0x0112;
    private const nint Close = 0xF060;

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint w, nint l);

    /// <summary>Laisse la fenêtre traiter tout ce qu'elle a reçu.</summary>
    private static void Settle(AppPc pc)
    {
        for (int i = 0; i < 3; i++) Thread.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Empty(pc.Ui.Errors);
        Assert.Empty(Failures);
    }

    [Fact]
    public void La_croix_ferme_depuis_les_premieres_pages()
    {
        using var area = new TestArea();
        void Try(string name, PcRole? role, Action<AppPc> goTo)
        {
            using var pc = new AppPc(area, name, new LoopbackNetworkView(0, 0), Thread);
            pc.Open(role);
            var (cross, isClosed) = Show(pc);
            goTo(pc);
            Settle(pc);
            Assert.False(isClosed());
            cross();
            TwoPcs.Until(isClosed, "fermeture depuis " + name, 5);
            Settle(pc);
        }

        Try("accueil", null, pc => pc.See<WelcomeViewModel>("accueil"));
        Try("code à taper", PcRole.Old, pc => pc.See<PairOldViewModel>("code à taper"));
        Try("autorisation", PcRole.New, pc => pc.See<FirewallViewModel>("autorisation"));
        Try("code affiché", PcRole.New, pc =>
        {
            pc.Click<FirewallViewModel>(p => p.AllowCommand);
            pc.See<PairNewViewModel>("code", p => p.Code.Length == 6);
        });
    }

    [Fact]
    public void Pendant_la_copie_la_croix_pose_une_seule_question()
    {
        using var two = new TwoApps(Thread);
        two.Fill(heavy: true);
        two.Pair();
        var (cross, isClosed) = Show(two.New);
        two.StartAndSeeMoving();
        two.New.Click<TransferViewModel>(p => p.PauseCommand); // Sinon la copie peut finir avant la dernière question.
        two.New.See<TransferViewModel>("pause", p => !p.IsMoving);

        cross();
        DialogViewModel? question = null;
        TwoPcs.Until(() => (question = two.New.Ui.Get(() => two.New.Main.Dialog)) is not null, "question");
        cross();
        Settle(two.New);
        Assert.Same(question, two.New.Ui.Get(() => two.New.Main.Dialog));
        Assert.False(isClosed());

        // « Continuer » : rien n'a changé, et la croix répond toujours.
        two.New.Answer(false);
        Settle(two.New);
        Assert.False(isClosed());
        cross();
        two.New.Answer(true);
        TwoPcs.Until(isClosed, "fermeture");
        Settle(two.New);
        two.New.EndProgram();

        // Rouverte, elle reprend et va au bout.
        two.New.Open();
        Show(two.New);
        two.New.See<TransferViewModel>("toujours en pause", p => !p.IsMoving && p.ResumeCommand.CanExecute(null));
        two.New.Click<TransferViewModel>(p => p.ResumeCommand);
        two.New.See<SummaryViewModel>("bilan");
        Settle(two.New);
        two.AssertIdentical();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_copie_finit_pendant_que_la_question_est_affichee(bool closesAnyway)
    {
        using var two = new TwoApps(Thread);
        two.Fill(heavy: true);
        two.Pair();
        var (cross, isClosed) = Show(two.New);
        two.StartAndSeeMoving();
        two.New.Click<TransferViewModel>(p => p.PauseCommand);
        two.Old.See<TransferViewModel>("pause sur l'ancien PC", p => !p.IsMoving && p.ResumeCommand.CanExecute(null));
        cross();
        TwoPcs.Until(() => two.New.Ui.Get(() => two.New.Main.Dialog) is not null, "question");
        two.Old.Click<TransferViewModel>(p => p.ResumeCommand); // Quelqu'un reprend sur l'autre PC.
        two.New.See<SummaryViewModel>("bilan sous la question");
        two.New.Answer(closesAnyway);
        if (closesAnyway)
        {
            // Le bilan n'a pas été vu : il attend la prochaine ouverture.
            TwoPcs.Until(isClosed, "fermeture");
            two.New.EndProgram();
            two.New.Open();
            (cross, isClosed) = Show(two.New);
            two.New.See<SummaryViewModel>("bilan retrouvé");
        }
        Settle(two.New);
        Assert.False(isClosed());
        cross();
        TwoPcs.Until(isClosed, "fermeture à la fin", 10);
        Settle(two.New);
        if (closesAnyway)
        {
            // Rouvert seulement pour montrer le bilan, le nouveau PC n'a plus rappelé l'ancien : celui-ci a gardé le sien, et se ferme seul.
            two.Old.See<SummaryViewModel>("bilan de l'ancien PC", p => !p.IsReachable);
            two.Old.Click<SummaryViewModel>(p => p.FinishCommand);
            TwoPcs.Until(() => two.Old.IsClosed, "fermeture de l'ancien PC");
        }
        else two.Old.See<EndViewModel>("l'ancien PC le sait");
        two.AssertIdentical();
    }
}
