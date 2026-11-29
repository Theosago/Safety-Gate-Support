using System.Windows.Threading;
using GateCommand.Views;

namespace GateCommand;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        // The daily spare-parts refresh registered with Windows Task Scheduler runs without a window.
        if (e.Args is [OperatorPartsSchedule.Argument])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = 1;
            try { code = await OperatorPartsSchedule.RunAsync(); }
            finally { Shutdown(code); }
            return;
        }

        // Design review: renders every page against an isolated sample library and exits.
        if (e.Args.Length == 2 && e.Args[0] == "--snapshot")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = 1;
            try { code = await SnapshotRunner.RunAsync(e.Args[1]); }
            catch (Exception error) { Console.Error.WriteLine("Snapshot run failed: " + error); }
            finally { Shutdown(code); }
            return;
        }

        var state = AppState.Load();
        ThemeSwitch.Apply(state.Dark);
        // Same per-user settings as Safety Gate Support: library folder, stockroom plant, Google sign-in and MaintainX key carry over.
        var data = new DataService(initializeSharedDefaults: false);
        var shell = new ShellWindow(data, state);
        MainWindow = shell;
        shell.Show();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (SnapshotRunner.Active) { SnapshotRunner.Unhandled(e.Exception); e.Handled = true; return; }
        try
        {
            Directory.CreateDirectory(AppState.Folder);
            File.AppendAllText(Path.Combine(AppState.Folder, "errors.log"), $"{DateTime.Now:u} {e.Exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception) { /* Logging must never hide the original problem. */ }
        if (MainWindow is { IsVisible: true } owner)
            MessageBox.Show(owner, e.Exception.Message + "\n\nNothing was closed. If this keeps happening, send errors.log from " + AppState.Folder + ".",
                "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning);
        else Console.Error.WriteLine(e.Exception);
        e.Handled = true;
    }
}
