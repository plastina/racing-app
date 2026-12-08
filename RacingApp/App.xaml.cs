using System.Threading;
using System.Windows;

namespace RacingApp;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\RacingStudio.SingleInstance";
    private const string ShowEventName = @"Local\RacingStudio.ShowWindow";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        HardwareSafety.Configure(e.Args);
        HardwareLog.Event($"Racing Studio {Updater.CurrentVersion} iniciado ({string.Join(' ', e.Args)})" +
                          (HardwareSafety.ReadOnly ? " em MODO SEGURO: nenhuma escrita no hardware" : ""));

        if (e.Args.Contains("--apply-saved"))
        {
            // Headless: apply and exit (kept for scripts; the logon task now uses --tray).
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = await StartupApplier.RunAsync();
            Shutdown(code);
            return;
        }

        Updater.FinishPendingUpdate(e.Args);

        // One instance only: two apps would fight over the same LED controllers. A second launch just brings
        // the running one to the front.
        _instanceMutex = new Mutex(true, InstanceMutexName, out bool firstInstance);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!firstInstance)
        {
            _showEvent.Set();
            Shutdown();
            return;
        }

        bool startInTray = e.Args.Contains("--tray");
        var window = new MainWindow { StartInTray = startInTray };
        if (startInTray)
        {
            // Never shown until the tray icon is clicked. Showing it minimized and hiding it afterwards left the
            // native window iconic, so the first "Abrir" brought back a minimized stub instead of the window.
            window.StartHidden();
        }
        else
        {
            window.Show();
        }

        SessionEnding += (_, _) => window.PrepareForSessionEnd();

        var listener = new Thread(() =>
        {
            while (_showEvent.WaitOne())
                Dispatcher.BeginInvoke(window.ShowFromTray);
        })
        { IsBackground = true, Name = "RacingStudio.ShowListener" };
        listener.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        HardwareLog.Event($"Racing Studio saindo (código {e.ApplicationExitCode})");
        HardwareLog.Flush();
        _showEvent?.Dispose();
        if (_instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not owned (second instance); nothing to release.
            }

            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
