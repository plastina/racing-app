using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace RacingApp;

/// <summary>
/// Safety rails around every hardware write the app makes:
/// <list type="bullet">
/// <item>Read-only mode (<c>--safe</c> or the file <c>%APPDATA%\RacingStudio\safe-mode</c>): sensors are still read,
/// but nothing is ever written to the Super I/O or to the SMBus devices.</item>
/// <item><see cref="HoldSmbus"/>: holds the system-wide <c>Global\Access_SMBUS.HTP.Method</c> mutex (the one HWiNFO,
/// LibreHardwareMonitor and RAMSPDToolkit use) for a whole multi-transaction operation, so another program can't slip
/// a transaction in between, e.g. between the ENE pointer write and the data write. RAMSPDToolkit takes the same mutex
/// again per transaction; Windows mutexes are re-entrant for the owning thread, so that nests.</item>
/// </list>
/// </summary>
public static class HardwareSafety
{
    private const string SmbusMutexName = @"Global\Access_SMBUS.HTP.Method";

    // Don't stall a frame for long behind another program; skipping a frame is harmless.
    private static readonly TimeSpan SmbusWait = TimeSpan.FromMilliseconds(500);

    private static readonly Lazy<Mutex?> SmbusMutex = new(OpenSmbusMutex);

    public static string SafeModeMarkerPath { get; } = Path.Combine(LightingSettings.FolderPath, "safe-mode");

    /// <summary>True when no hardware writes may happen. Set once at startup.</summary>
    public static bool ReadOnly { get; private set; }

    public static void Configure(string[] args) =>
        ReadOnly = args.Contains("--safe") || File.Exists(SafeModeMarkerPath);

    /// <summary>
    /// Acquires the global SMBus mutex for the caller's whole operation; returns null (and logs it) when another
    /// program held it for longer than <see cref="SmbusWait"/>, in which case the caller must not touch the bus.
    /// Must be disposed on the same thread.
    /// </summary>
    public static IDisposable? HoldSmbus(string what)
    {
        Mutex? mutex = SmbusMutex.Value;
        if (mutex is null)
        {
            // Couldn't open it at all: RAMSPDToolkit still locks each transaction, so carry on.
            return NoLock.Instance;
        }

        var clock = Stopwatch.StartNew();
        bool owned;
        try
        {
            owned = mutex.WaitOne(SmbusWait);
        }
        catch (AbandonedMutexException)
        {
            // The previous owner died mid-operation; we own it now.
            HardwareLog.Event($"SMBus mutex abandonado por outro processo (antes de {what})");
            owned = true;
        }

        if (!owned)
        {
            HardwareLog.Event($"SMBus ocupado por outro programa por mais de {SmbusWait.TotalMilliseconds:0} ms; {what} pulado");
            return null;
        }

        if (clock.ElapsedMilliseconds >= 50)
            HardwareLog.Event($"SMBus: esperou {clock.ElapsedMilliseconds} ms pelo mutex global antes de {what}");
        return new Release(mutex);
    }

    private static Mutex? OpenSmbusMutex()
    {
        try
        {
            return new Mutex(false, SmbusMutexName);
        }
        catch (UnauthorizedAccessException)
        {
            try
            {
                return Mutex.OpenExisting(SmbusMutexName);
            }
            catch (Exception ex)
            {
                HardwareLog.Event($"Não foi possível abrir {SmbusMutexName}: {ex.Message}");
                return null;
            }
        }
    }

    private sealed class Release(Mutex mutex) : IDisposable
    {
        public void Dispose() => mutex.ReleaseMutex();
    }

    private sealed class NoLock : IDisposable
    {
        public static readonly NoLock Instance = new();

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Append-only log of every hardware write (one line per operation, plus every failed transaction), to line up with
/// external monitoring logs. Files: <c>%APPDATA%\RacingStudio\hw-YYYY-MM-DD.log</c>, kept for 14 days. Lines are
/// queued and written by a background thread so logging never delays a bus transaction.
/// Format: <c>timestamp ; target ; address ; register(s) ; value(s) ; result ; duration</c>.
/// </summary>
public static class HardwareLog
{
    private const int KeepDays = 14;

    private static readonly BlockingCollection<string> Queue = new(boundedCapacity: 10_000);
    private static readonly Thread Writer = StartWriter();

    public static string FolderPath => LightingSettings.FolderPath;

    public static void Write(string target, int address, string registers, string values, bool ok, TimeSpan duration) =>
        Enqueue($"{target};0x{address:X2};{registers};{values};{(ok ? "ok" : "FALHOU")};{duration.TotalMilliseconds:0.0}ms");

    public static void Event(string text) => Enqueue($"evento;;;;;{text};");

    /// <summary>Writes out what is queued (called on exit; waits at most 2 s).</summary>
    public static void Flush()
    {
        Queue.CompleteAdding();
        Writer.Join(TimeSpan.FromSeconds(2));
    }

    private static void Enqueue(string line)
    {
        // Drop rather than block if the disk is stuck; the hardware path must never wait on logging.
        if (!Queue.IsAddingCompleted)
            Queue.TryAdd($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff};{line}");
    }

    private static Thread StartWriter()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "RacingStudio.HardwareLog", Priority = ThreadPriority.BelowNormal };
        thread.Start();
        return thread;
    }

    private static void Run()
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            DeleteOld();
        }
        catch (Exception)
        {
            // Best effort.
        }

        foreach (string line in Queue.GetConsumingEnumerable())
        {
            try
            {
                string path = Path.Combine(FolderPath, $"hw-{DateTime.Now:yyyy-MM-dd}.log");
                var batch = new StringBuilder(line).Append(Environment.NewLine);
                while (batch.Length < 64 * 1024 && Queue.TryTake(out string? next))
                    batch.Append(next).Append(Environment.NewLine);
                File.AppendAllText(path, batch.ToString(), Encoding.UTF8);
            }
            catch (Exception)
            {
                // Logging is best effort; never let it take the app down.
            }
        }
    }

    private static void DeleteOld()
    {
        foreach (string file in Directory.EnumerateFiles(FolderPath, "hw-*.log"))
        {
            if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-KeepDays))
                File.Delete(file);
        }
    }
}
