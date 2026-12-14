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

    public static string SafeModeMarkerPath => MarkerPath("safe-mode");

    /// <summary>True when no hardware writes may happen. Set once at startup.</summary>
    public static bool ReadOnly { get; private set; }

    /// <summary>
    /// Diagnostic: no app-computed lighting effects (the continuous per-frame SMBus writes). An app effect the user
    /// picked is replaced by the static colour on the chips. Chip effects and one-off applies still work.
    /// </summary>
    public static bool NoEffects { get; private set; }

    /// <summary>Diagnostic: the Super I/O is never written; every fan header stays on the BIOS control.</summary>
    public static bool NoFans { get; private set; }

    /// <summary>
    /// Diagnostic: the SMBus is never touched (no LED reads or writes, no SPD scan by LibreHardwareMonitor); only the
    /// CPU sensors (and the Super I/O ones, if <see cref="AllowSuperIo"/>) are read. Implies <see cref="ReadOnly"/>,
    /// <see cref="NoEffects"/> and <see cref="NoFans"/>.
    /// </summary>
    public static bool SensorsOnly { get; private set; }

    /// <summary>
    /// Opt-in (<c>--superio</c> or the marker file <c>superio</c>): lets LibreHardwareMonitor open the board's Super I/O
    /// (ITE IT8625E) for fan speeds, voltages and fan control. Off by default because the BIOS reads its thermal zone
    /// (<c>\_TZ.THRM</c>) through the same index/data ports (0xA25/0xA26) with no lock at all: if the app moves the
    /// index between the BIOS's write and read, the BIOS can read 0x7F from another register, take it as 127 °C (over
    /// the 400 K <c>_CRT</c>) and Windows does an emergency thermal shutdown. No mutex helps, since the BIOS ignores them.
    /// </summary>
    public static bool AllowSuperIo { get; private set; }

    public static string MarkerPath(string name) => Path.Combine(LightingSettings.FolderPath, name);

    /// <summary>
    /// Reads the switches from the command line (<c>--safe</c>, <c>--no-effects</c>, <c>--no-fans</c>,
    /// <c>--sensors-only</c>) or from marker files of the same name (without the dashes; <c>safe-mode</c> for
    /// <c>--safe</c>) in <c>%APPDATA%\RacingStudio</c>, so they also apply to the logon task.
    /// </summary>
    public static void Configure(string[] args)
    {
        bool On(string flag, string marker) => args.Contains(flag) || File.Exists(MarkerPath(marker));

        SensorsOnly = On("--sensors-only", "sensors-only");
        ReadOnly = SensorsOnly || On("--safe", "safe-mode");
        NoEffects = SensorsOnly || On("--no-effects", "no-effects");
        NoFans = SensorsOnly || On("--no-fans", "no-fans");
        AllowSuperIo = On("--superio", "superio");
    }

    /// <summary>Short description of the active switches for the log and the window, or null when none is on.</summary>
    public static string? Describe()
    {
        var parts = new List<string>();
        if (SensorsOnly)
            parts.Add("só sensores (SMBus nunca acessado)");
        else
        {
            if (ReadOnly)
                parts.Add("modo seguro (nenhuma escrita)");
            if (NoEffects)
                parts.Add("sem efeitos do app");
            if (NoFans)
                parts.Add("fans sempre na BIOS");
        }

        if (AllowSuperIo)
            parts.Add("Super I/O LIGADO (risco de desligamento térmico falso)");

        return parts.Count == 0 ? null : "DIAGNÓSTICO: " + string.Join(", ", parts);
    }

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
/// Format: <c>timestamp ; target ; address ; register(s) ; value(s) ; result ; duration ; detail</c>, where detail
/// (SMBus only) lists the retries and the status code of each failed attempt, e.g.
/// <c>status=NAK 0x80070002 retentativas=3 erros=A8 NAK 0x80070002 | ...</c> (see <see cref="SmbusStatus"/>).
/// Once a minute, each target that was written gets a count line:
/// <c>timestamp ; target ; address ; por minuto HH:mm ; ok=N retentado=N falhou=N ; contagem ; ; códigos ...</c>,
/// where ok succeeded at the first attempt, retentado after repeating a transaction and falhou not at all.
/// </summary>
public static class HardwareLog
{
    private const int KeepDays = 14;

    private static readonly BlockingCollection<string> Queue = new(boundedCapacity: 10_000);
    private static readonly Thread Writer = StartWriter();

    private static readonly object CountsLock = new();
    private static readonly Dictionary<(string Target, int Address), MinuteCount> Counts = new();
    private static DateTime _countsMinute = CurrentMinute();
    private static readonly Timer MinuteTimer = new(_ => OnMinute(), null, UntilNextMinute(), Timeout.InfiniteTimeSpan);

    public static string FolderPath => LightingSettings.FolderPath;

    public static void Write(string target, int address, string registers, string values, bool ok, TimeSpan duration,
                             SmbusOperation? smbus = null)
    {
        Count(target, address, ok, smbus);
        Enqueue($"{target};0x{address:X2};{registers};{values};{(ok ? "ok" : "FALHOU")};{duration.TotalMilliseconds:0.0}ms;{smbus?.Detail()}");
    }

    public static void Event(string text) => Enqueue($"evento;;;;;{text};");

    /// <summary>Writes out what is queued (called on exit; waits at most 2 s).</summary>
    public static void Flush()
    {
        WriteCounts();
        Queue.CompleteAdding();
        Writer.Join(TimeSpan.FromSeconds(2));
    }

    private static void Count(string target, int address, bool ok, SmbusOperation? smbus)
    {
        lock (CountsLock)
        {
            if (!Counts.TryGetValue((target, address), out MinuteCount? count))
                Counts[(target, address)] = count = new MinuteCount();

            if (!ok)
                count.Failed++;
            else if (smbus is { Retries: > 0 })
                count.Retried++;
            else
                count.Ok++;

            foreach (int code in smbus?.ErrorCodes ?? Enumerable.Empty<int>())
                count.Codes[code] = count.Codes.GetValueOrDefault(code) + 1;
        }
    }

    private static void OnMinute()
    {
        WriteCounts();
        MinuteTimer.Change(UntilNextMinute(), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Logs and resets the counts of the minute that just ended (or of the part of it, on exit).</summary>
    private static void WriteCounts()
    {
        lock (CountsLock)
        {
            string minute = $"{_countsMinute:HH:mm}";
            foreach (((string target, int address), MinuteCount count) in Counts.Where(c => c.Value.Total > 0))
            {
                string codes = count.Codes.Count == 0
                    ? ""
                    : "códigos " + string.Join(", ", count.Codes.OrderByDescending(c => c.Value).Select(c => $"{SmbusStatus.Describe(c.Key)}={c.Value}"));
                Enqueue($"{target};0x{address:X2};por minuto {minute};ok={count.Ok} retentado={count.Retried} falhou={count.Failed};contagem;;{codes}");
            }

            Counts.Clear();
            _countsMinute = CurrentMinute();
        }
    }

    private static DateTime CurrentMinute()
    {
        DateTime now = DateTime.Now;
        return new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Kind);
    }

    private static TimeSpan UntilNextMinute() => CurrentMinute().AddMinutes(1) - DateTime.Now + TimeSpan.FromMilliseconds(50);

    private static void Enqueue(string line)
    {
        // Drop rather than block if the disk is stuck; the hardware path must never wait on logging.
        try
        {
            if (!Queue.IsAddingCompleted)
                Queue.TryAdd($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff};{line}");
        }
        catch (InvalidOperationException)
        {
            // Flush completed the queue between the check and the add (the minute timer runs on its own thread).
        }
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

    private sealed class MinuteCount
    {
        public int Ok;
        public int Retried;
        public int Failed;
        public readonly Dictionary<int, int> Codes = new();

        public int Total => Ok + Retried + Failed;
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
