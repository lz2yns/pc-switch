using System.Windows;
using System.Windows.Threading;
using PcSwitch.Core;

namespace PcSwitch.App;

public partial class App : Application
{
    private bool _failing;

    /// <summary>Annonce une panne à l'utilisateur ; remplacé dans les tests.</summary>
    internal Action<string> Tell { get; set; } = text => MessageBox.Show(text, "PC Switch", MessageBoxButton.OK, MessageBoxImage.Warning);

    public App()
    {
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Write("Tâche en échec : " + e.Exception);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Report(e.Exception);
        Shutdown(1);
    }

    /// <summary>Une panne imprévue se dit clairement ; l'avancement est dans le journal, donc rien n'est perdu.</summary>
    private void Report(Exception? error)
    {
        Log.Write("PANNE : " + error);
        if (_failing) return;
        _failing = true;
        Tell("PC Switch a rencontré un problème imprévu et doit se fermer.\n\nRien n'est perdu : rouvrez-le sur les deux PC et le transfert reprendra où il en était.\n\nDétail pour un technicien : " + error?.GetType().Name + ", " + error?.Message);
    }
}
