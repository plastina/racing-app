using System.Diagnostics;

namespace RacingApp;

/// <summary>
/// Names the negative results RAMSPDToolkit returns for a PawnIO SMBus transaction. The PIIX4 module maps the host
/// status register to an NTSTATUS, Windows turns it into a Win32 error and LibreHardwareMonitor's <c>ExecuteHr</c>
/// into <c>HRESULT_FROM_WIN32</c>, so:
/// <list type="bullet">
/// <item>DEV_ERR (0x04, no ACK) → STATUS_NO_SUCH_DEVICE → ERROR_NO_SUCH_DEVICE (433) → 0x800701B1 on Windows 11, the
/// code seen on the B450GT; older NTSTATUS tables say ERROR_FILE_NOT_FOUND → 0x80070002, so both are named NAK</item>
/// <item>FAILED (0x10) or BUS_ERR/collision (0x08) → STATUS_IO_DEVICE_ERROR → ERROR_IO_DEVICE → 0x8007045D
/// (the two bits give the same code)</item>
/// <item>status not clear before starting → STATUS_DEVICE_BUSY → ERROR_BUSY → 0x800700AA</item>
/// <item>HOST_BUSY still set after 64 ms (the module then KILLs the transaction) → STATUS_IO_TIMEOUT →
/// ERROR_SEM_TIMEOUT → 0x80070079</item>
/// </list>
/// </summary>
public static class SmbusStatus
{
    public const int Nak = unchecked((int)0x800701B1);
    public const int NakOldMapping = unchecked((int)0x80070002);
    public const int FailedOrCollision = unchecked((int)0x8007045D);
    public const int Busy = unchecked((int)0x800700AA);
    public const int Timeout = unchecked((int)0x80070079);

    public static string Name(int code) => code switch
    {
        Nak or NakOldMapping => "NAK",
        FailedOrCollision => "FAILED/BUS_ERR",
        Busy => "BUSY",
        Timeout => "TIMEOUT",
        _ => "desconhecido",
    };

    public static string Describe(int code) => $"{Name(code)} 0x{unchecked((uint)code):X8}";

    /// <summary>
    /// Worth repeating after a short pause: the device or the bus refused this one transaction. Not a timeout (the module has
    /// already waited 64 ms and reset the controller) nor an unknown code (e.g. a bad parameter, which won't change).
    /// </summary>
    public static bool IsTransient(int code) => code is Nak or NakOldMapping or FailedOrCollision or Busy;
}

/// <summary>
/// One logged SMBus operation on the 5V LED MCU (e.g. a frame: colour bytes and apply). <see cref="Run"/> repeats the
/// whole operation, not just the refused transaction, so a colour is never applied half written. Every failed
/// transaction is kept for the log. Only use it for operations that can be repeated safely from the start.
/// </summary>
public sealed class SmbusOperation
{
    // Pause before each new attempt, with no lock held. Spun, not slept: Thread.Sleep(1) can last a 15.6 ms timer tick.
    private static readonly double[] RetryPausesMs = { 1, 2 };

    private readonly List<string> _errors = new();
    private readonly Stopwatch _busTime = new();

    /// <summary>Times <see cref="Run"/> got the bus; 0 when another program held it, so nothing was sent.</summary>
    public int Attempts { get; private set; }

    /// <summary>Number of times the whole operation was repeated.</summary>
    public int Retries => Math.Max(0, Attempts - 1);

    /// <summary>Time spent with the bus held, without the pauses between attempts.</summary>
    public TimeSpan BusTime => _busTime.Elapsed;

    /// <summary>Status of the last transaction that failed in the latest attempt, or 0 when none did.</summary>
    public int FailureCode { get; private set; }

    /// <summary>Status code of every failed transaction, recovered or not, for the per-minute count.</summary>
    public List<int> ErrorCodes { get; } = new();

    /// <summary>
    /// Runs <paramref name="attempt"/> holding <paramref name="gate"/> and the global SMBus mutex. When it fails with a
    /// transient status, releases both, pauses and runs it again from the start. The caller must not hold either lock.
    /// </summary>
    public bool Run(object gate, string what, Func<bool> attempt)
    {
        for (int pause = 0; ; pause++)
        {
            lock (gate)
            {
                using IDisposable? hold = HardwareSafety.HoldSmbus(what);
                if (hold is null)
                    return false;

                Attempts++;
                FailureCode = 0;
                _busTime.Start();
                bool ok = attempt();
                _busTime.Stop();
                if (ok)
                    return true;
            }

            if (pause >= RetryPausesMs.Length || !SmbusStatus.IsTransient(FailureCode))
                return false;
            Pause(RetryPausesMs[pause]);
        }
    }

    /// <summary>Keeps the status of a transaction made inside <see cref="Run"/> when it failed, and returns it.</summary>
    public int Check(int register, int result)
    {
        if (result < 0)
        {
            _errors.Add($"{register:X2} {SmbusStatus.Describe(result)}");
            ErrorCodes.Add(result);
            FailureCode = result;
        }

        return result;
    }

    /// <summary>Text for the log's detail column: empty when the first attempt succeeded.</summary>
    public string Detail()
    {
        if (_errors.Count == 0)
            return "";

        string detail = $"retentativas={Retries} erros={string.Join(" | ", _errors)}";
        return FailureCode < 0 ? $"status={SmbusStatus.Describe(FailureCode)} {detail}" : detail;
    }

    private static void Pause(double milliseconds)
    {
        long until = Stopwatch.GetTimestamp() + (long)(milliseconds * Stopwatch.Frequency / 1000);
        var spin = new SpinWait();
        while (Stopwatch.GetTimestamp() < until)
            spin.SpinOnce(sleep1Threshold: -1);
    }
}
