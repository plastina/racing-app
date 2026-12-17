using System.Threading;
using System.Windows;

namespace RacingApp;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\RacingStudio.SingleInstance";
    private const string ShowEventName = @"Local\RacingStudio.ShowWindow";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private MainWindow? _window;
    private int _fatalHandled;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Without these, an exception in a timer or a background task ends the process without OnClosed, i.e. without
        // giving the fans back to the BIOS. The process still ends (state after an unknown failure can't be trusted).
        DispatcherUnhandledException += (_, args) => OnFatal("interface", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => OnFatal("thread", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            HardwareLog.Event($"Exceção não observada em tarefa: {args.Exception.GetBaseException().Message}");
            args.SetObserved();
        };

        HardwareSafety.Configure(e.Args);
        HardwareLog.Detailed = LightingSettings.Load()?.DetailedLog ?? false;
        HardwareLog.Event($"Racing Studio {Updater.CurrentVersion} iniciado ({string.Join(' ', e.Args)})" +
                          (HardwareSafety.Describe() is string diagnostic ? $" · {diagnostic}" : ""));
        if (HardwareLog.Detailed)
            HardwareLog.Event("Log detalhado LIGADO (logDetalhado em settings.json): uma linha por escrita, cerca de 130 MB por dia com efeito do app");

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
        _window = window;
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

    private void OnFatal(string where, Exception? ex)
    {
        if (Interlocked.Exchange(ref _fatalHandled, 1) != 0)
            return;

        HardwareLog.Event($"ERRO FATAL ({where}): {ex?.GetType().Name}: {ex?.Message}");
        HardwareLog.Event($"Pilha: {ex?.StackTrace?.Replace(Environment.NewLine, " | ")}");
        if (_window is MainWindow window)
        {
            // Off this thread and bounded: the failure may have happened while a hardware lock was held.
            bool done = Task.Run(window.EmergencyRestore).Wait(TimeSpan.FromSeconds(3));
            HardwareLog.Event(done ? "Fans devolvidas à BIOS antes de fechar" : "Não deu para devolver as fans à BIOS em 3 s");
        }

        HardwareLog.Flush();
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
