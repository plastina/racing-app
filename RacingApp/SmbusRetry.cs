using System.Diagnostics;

namespace RacingApp;

/// <summary>
/// Names the negative results RAMSPDToolkit returns for a PawnIO SMBus transaction. The PIIX4 module maps the host
/// status register to an NTSTATUS, Windows turns it into a Win32 error and LibreHardwareMonitor's <c>ExecuteHr</c>
/// into <c>HRESULT_FROM_WIN32</c>, so:
/// <list type="bullet">
/// <item>DEV_ERR (0x04, no ACK) → STATUS_NO_SUCH_DEVICE → ERROR_FILE_NOT_FOUND → 0x80070002</item>
/// <item>FAILED (0x10) or BUS_ERR/collision (0x08) → STATUS_IO_DEVICE_ERROR → ERROR_IO_DEVICE → 0x8007045D
/// (the two bits give the same code)</item>
/// <item>status not clear before starting → STATUS_DEVICE_BUSY → ERROR_BUSY → 0x800700AA</item>
/// <item>HOST_BUSY still set after 64 ms (the module then KILLs the transaction) → STATUS_IO_TIMEOUT →
/// ERROR_SEM_TIMEOUT → 0x80070079</item>
/// </list>
/// </summary>
public static class SmbusStatus
{
    public const int Nak = unchecked((int)0x80070002);
    public const int FailedOrCollision = unchecked((int)0x8007045D);
    public const int Busy = unchecked((int)0x800700AA);
    public const int Timeout = unchecked((int)0x80070079);

    public static string Name(int code) => code switch
    {
        Nak => "NAK",
        FailedOrCollision => "FAILED/BUS_ERR",
        Busy => "BUSY",
        Timeout => "TIMEOUT",
        _ => "?",
    };

    public static string Describe(int code) => $"{Name(code)} 0x{unchecked((uint)code):X8}";

    /// <summary>
    /// Worth repeating at once: the device or the bus refused this one transaction. Not a timeout (the module has
    /// already waited 64 ms and reset the controller) nor an unknown code (e.g. a bad parameter, which won't change).
    /// </summary>
    public static bool IsTransient(int code) => code is Nak or FailedOrCollision or Busy;
}

/// <summary>
/// One logged SMBus operation (e.g. a frame: colour bytes and apply). Each transaction goes through
/// <see cref="Transaction"/>, which repeats it after a short pause when it fails with a transient status, and keeps
/// every failed attempt for the log. Only use it for transactions that can be repeated safely: a byte written to a
/// register of the 5V LED MCU, or a register read.
/// </summary>
public sealed class SmbusOperation
{
    // Pause before each new attempt. Spun, not slept: Thread.Sleep would round up to the 15.6 ms timer tick while
    // the SMBus mutex is held. Worst case ~7.5 ms of spinning, inside a 100 ms frame, on ~0.1 % of the transactions.
    private static readonly double[] RetryPausesMs = { 0.5, 2, 5 };

    private readonly List<string> _errors = new();

    /// <summary>Number of repeated transactions.</summary>
    public int Retries { get; private set; }

    /// <summary>Status of the transaction that made the operation fail, or 0 when none did.</summary>
    public int FailureCode { get; private set; }

    /// <summary>Status code of every failed attempt, recovered or not, for the per-minute count.</summary>
    public List<int> ErrorCodes { get; } = new();

    public int Transaction(int register, Func<int> call)
    {
        int result = call();
        for (int attempt = 0; result < 0 && attempt < RetryPausesMs.Length && SmbusStatus.IsTransient(result); attempt++)
        {
            Record(register, result);
            Pause(RetryPausesMs[attempt]);
            Retries++;
            result = call();
        }

        if (result < 0)
        {
            Record(register, result);
            FailureCode = result;
        }

        return result;
    }

    /// <summary>Text for the log's detail column: empty when the first attempt of every transaction succeeded.</summary>
    public string Detail()
    {
        if (_errors.Count == 0)
            return "";

        string detail = $"retentativas={Retries} erros={string.Join(" | ", _errors)}";
        return FailureCode < 0 ? $"status={SmbusStatus.Describe(FailureCode)} {detail}" : detail;
    }

    private void Record(int register, int code)
    {
        _errors.Add($"{register:X2} {SmbusStatus.Describe(code)}");
        ErrorCodes.Add(code);
    }

    private static void Pause(double milliseconds)
    {
        long until = Stopwatch.GetTimestamp() + (long)(milliseconds * Stopwatch.Frequency / 1000);
        var spin = new SpinWait();
        while (Stopwatch.GetTimestamp() < until)
            spin.SpinOnce(sleep1Threshold: -1);
    }
}
