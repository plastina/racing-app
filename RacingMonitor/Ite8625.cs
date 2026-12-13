using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RacingMonitor;

/// <summary>
/// The SmartGuardian (automatic fan control) registers of one PWM output of the ITE IT8625E, as the Linux it87 driver
/// documents them for chips with the "newer" auto-PWM: per output a block at 0x60/0x68/0x70/0x78/0xA0/0xA8 holding
/// the fan-off, start and full-speed temperatures (+0, +1, +2, °C), the start duty (+3, 0–255; the duty itself in
/// manual mode), the slope (+4, bits 0–6, in 1/8 duty steps per °C) and the hysteresis (+5, bits 0–4). The control
/// register (0x15/0x16/0x17/0x1E/0x1F/0x92) has bit 7 = automatic mode and bits 3–5 = which TMPIN the curve follows.
/// </summary>
public sealed record SmartGuardianChannel(
    int Index, byte Control, byte OffTemp, byte StartTemp, byte FullTemp, byte StartPwm, byte Slope, byte Hysteresis)
{
    public bool IsAutomatic => (Control & 0x80) != 0;

    /// <summary>1-based TMPIN the curve follows (TMPIN1 is register 0x29, the one the BIOS thermal zone reads).</summary>
    public int TemperatureInput => ((Control >> 3) & 0x07) + 1;

    public float StartPercent => StartPwm / 2.55f;

    /// <summary>Duty increase per °C above the start temperature, in percent.</summary>
    public float SlopePercentPerDegree => (Slope & 0x7F) / 8f / 2.55f;

    /// <summary>The duty the chip outputs at <paramref name="temperature"/>, in percent (ignoring hysteresis and the fan-off point).</summary>
    public float PercentAt(float temperature)
    {
        if (temperature >= FullTemp)
            return 100;
        if (temperature <= StartTemp)
            return StartPercent;
        return Math.Min(100, StartPercent + (temperature - StartTemp) * SlopePercentPerDegree);
    }

    /// <summary>
    /// This output with a linear curve: <paramref name="startPercent"/> up to <paramref name="startTemp"/>, rising
    /// evenly to 100 % at <paramref name="fullTemp"/> (and 100 % above it, enforced by the chip itself).
    /// </summary>
    public SmartGuardianChannel WithCurve(int startTemp, float startPercent, int fullTemp) =>
        WithCurve(TemperatureInput is >= 1 and <= 6 ? TemperatureInput : 1, startTemp, startPercent,
                  fullTemp > startTemp ? (100 - startPercent) / (fullTemp - startTemp) : 0, fullTemp);

    /// <summary>
    /// This output in automatic mode following TMPIN<paramref name="temperatureInput"/>: <paramref name="startPercent"/>
    /// up to <paramref name="startTemp"/>, then +<paramref name="percentPerDegree"/> per °C, and 100 % from
    /// <paramref name="fullTemp"/> on (the chip enforces that step itself). The fan never stops (fan-off point 0 °C);
    /// the hysteresis and the slope's bit 7 are kept as the BIOS set them.
    /// </summary>
    public SmartGuardianChannel WithCurve(int temperatureInput, int startTemp, float startPercent, float percentPerDegree, int fullTemp)
    {
        if (temperatureInput is < 1 or > 6)
            throw new ArgumentOutOfRangeException(nameof(temperatureInput), "o IT8625E tem TMPIN1 a TMPIN6");
        if (startTemp < 0 || fullTemp > 100 || fullTemp <= startTemp)
            throw new ArgumentOutOfRangeException(nameof(fullTemp), "a temperatura de 100 % precisa ser maior que a inicial");
        byte startPwm = (byte)Math.Clamp(MathF.Round(startPercent * 2.55f), 0, 255);
        int slope = (int)MathF.Round(Math.Max(percentPerDegree, 0) * 2.55f * 8);
        // An output the BIOS left in manual mode holds a duty in bits 0-6; only an automatic one's other bits are kept.
        int otherBits = IsAutomatic ? Control & 0x47 : 0;
        return this with
        {
            Control = (byte)(0x80 | ((temperatureInput - 1) << 3) | otherBits),
            OffTemp = 0,
            StartTemp = (byte)startTemp,
            FullTemp = (byte)fullTemp,
            StartPwm = startPwm,
            Slope = (byte)((Slope & 0x80) | Math.Clamp(slope, 0, 0x7F)),
        };
    }

    /// <summary>Short description for the fan panel.</summary>
    public string Summary() => IsAutomatic
        ? $"{StartPercent:0} % até {StartTemp} °C → 100 % em {FullTemp} °C"
        : $"fixa em {StartPercent:0} %";

    public string Describe() =>
        $"PWM{Index + 1}: {(IsAutomatic ? "automático" : "MANUAL")}, segue TMPIN{TemperatureInput}; " +
        $"desliga < {OffTemp} °C, {StartPercent:0} % a partir de {StartTemp} °C, +{SlopePercentPerDegree:0.0} %/°C, " +
        $"100 % a partir de {FullTemp} °C (histerese {Hysteresis & 0x1F} °C)  " +
        $"[ctrl 0x{Control:X2}; 0x{OffTemp:X2} 0x{StartTemp:X2} 0x{FullTemp:X2} 0x{StartPwm:X2} 0x{Slope:X2} 0x{Hysteresis:X2}]";
}

/// <summary>
/// One short, exclusive burst of access to the IT8625E's hardware monitor through PawnIO's LpcIO module (the one
/// LibreHardwareMonitor ships), meant to happen once per boot rather than every second. The BIOS reads its ACPI thermal
/// zone through the same index/data ports (0xA25/0xA26) without any lock, so every access here is a (tiny) chance of
/// making it read the wrong register; keep sessions rare and short.
/// <para>Each register read checks that the index port still holds what was written (as LibreHardwareMonitor does), and
/// every write is read back, so a collision with the BIOS is detected and retried instead of silently corrupting a value.
/// Only bank 0 is touched, and the session refuses to start if another bank is selected.</para>
/// </summary>
public sealed class Ite8625Session : IDisposable
{
    public const int ChannelCount = 6;
    public const ushort ExpectedBase = 0x0A20;

    private const ushort ConfigIndexPort = 0x2E;
    private const ushort ConfigDataPort = 0x2F;
    private const byte LdnRegister = 0x07;
    private const byte ChipIdRegister = 0x20;
    private const byte BaseAddressRegister = 0x60;
    private const byte EnvironmentControllerLdn = 0x04;
    private const ushort ChipId = 0x8625;
    private const byte BankRegister = 0x06;
    private const string IsaBusMutexName = @"Global\Access_ISABUS.HTP.Method";
    private const string ModuleResource = "LibreHardwareMonitor.Resources.PawnIo.LpcIO.bin";

    private static readonly byte[] ControlRegisters = [0x15, 0x16, 0x17, 0x1E, 0x1F, 0x92];
    private static readonly byte[] BlockBases = [0x60, 0x68, 0x70, 0x78, 0xA0, 0xA8];

    // Tachometer counts (low, high byte) of FAN1-FAN5, as in the it87 driver.
    private static readonly byte[] FanCountLow = [0x0D, 0x0E, 0x0F, 0x80, 0x82];
    private static readonly byte[] FanCountHigh = [0x18, 0x19, 0x1A, 0x81, 0x83];

    private readonly PawnIoModule _module;
    private readonly Mutex _mutex;
    private readonly ushort _indexPort;
    private readonly ushort _dataPort;

    private Ite8625Session(PawnIoModule module, Mutex mutex, ushort address)
    {
        _module = module;
        _mutex = mutex;
        _indexPort = (ushort)(address + 5);
        _dataPort = (ushort)(address + 6);
    }

    /// <summary>Number of port operations so far, for the log (to show how small the burst was).</summary>
    public int PortOperations => _module.Operations;

    /// <summary>
    /// Takes the global ISA bus mutex (shared with LibreHardwareMonitor and HWiNFO, not the BIOS), loads the LpcIO
    /// module, checks the chip at 0x2E is an IT8625E with its hardware monitor at 0xA20 and bank 0 selected.
    /// Throws when anything doesn't match; nothing has been written at that point.
    /// </summary>
    public static Ite8625Session Open(TimeSpan mutexWait)
    {
        Mutex mutex = OpenMutex();
        try
        {
            if (!mutex.WaitOne(mutexWait))
                throw new TimeoutException("outro programa está usando o Super I/O (mutex ISABUS ocupado)");
        }
        catch (AbandonedMutexException)
        {
            // The previous owner died; we own it now.
        }

        PawnIoModule? module = null;
        try
        {
            module = PawnIoModule.Load(typeof(LibreHardwareMonitor.Hardware.Computer).Assembly, ModuleResource);
            module.Execute("ioctl_select_slot", [0], 0);

            // Enter the ITE configuration mode, read the chip id and the hardware monitor's base, leave it again.
            foreach (byte key in new byte[] { 0x87, 0x01, 0x55, 0x55 })
                module.Execute("ioctl_pio_outb", [ConfigIndexPort, key], 0);
            ushort address;
            try
            {
                ushort id = (ushort)module.Execute("ioctl_superio_inw", [ChipIdRegister], 1)[0];
                if (id != ChipId)
                    throw new NotSupportedException($"o Super I/O em 0x2E não é um IT8625E (id 0x{id:X4})");
                module.Execute("ioctl_find_bars", [], 0);
                module.Execute("ioctl_superio_outb", [LdnRegister, EnvironmentControllerLdn], 0);
                address = (ushort)module.Execute("ioctl_superio_inw", [BaseAddressRegister], 1)[0];
            }
            finally
            {
                module.Execute("ioctl_pio_outb", [ConfigIndexPort, 0x02], 0);
                module.Execute("ioctl_pio_outb", [ConfigDataPort, 0x02], 0);
            }

            if (address != ExpectedBase)
                throw new NotSupportedException($"o monitor de hardware do IT8625E está em 0x{address:X4}, não em 0x{ExpectedBase:X4}");

            var session = new Ite8625Session(module, mutex, address);
            byte bank = session.Read(BankRegister);
            if ((bank & 0x60) != 0)
                throw new InvalidOperationException($"o IT8625E está no banco {(bank >> 5) & 0x03}, não no 0; nada foi alterado");
            return session;
        }
        catch
        {
            module?.Dispose();
            mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }
    }

    public SmartGuardianChannel ReadChannel(int index)
    {
        byte b = BlockBases[index];
        return new SmartGuardianChannel(index, Read(ControlRegisters[index]), Read(b), Read((byte)(b + 1)), Read((byte)(b + 2)),
                                        Read((byte)(b + 3)), Read((byte)(b + 4)), Read((byte)(b + 5)));
    }

    /// <summary>Current reading of TMPIN<paramref name="input"/> (1-based, register 0x29 + n − 1), in °C.</summary>
    public sbyte ReadTemperature(int input) => (sbyte)Read((byte)(0x29 + input - 1));

    /// <summary>Speed of FAN<paramref name="fan"/> (1-5) in RPM; 0 when stopped or not connected.</summary>
    public int ReadFanRpm(int fan)
    {
        int count = Read(FanCountLow[fan - 1]) | (Read(FanCountHigh[fan - 1]) << 8);
        return count is 0 or 0xFFFF ? 0 : 1_350_000 / (count * 2);
    }

    /// <summary>
    /// Writes only the registers of <paramref name="target"/> that differ from <paramref name="current"/> (what was
    /// just read), curve block first and the control register last, and returns the read-back.
    /// </summary>
    public SmartGuardianChannel WriteChanges(SmartGuardianChannel current, SmartGuardianChannel target)
    {
        if (current.Index != target.Index)
            throw new ArgumentException("canais diferentes", nameof(target));
        byte b = BlockBases[target.Index];
        WriteIfChanged(b, current.OffTemp, target.OffTemp);
        WriteIfChanged((byte)(b + 1), current.StartTemp, target.StartTemp);
        WriteIfChanged((byte)(b + 2), current.FullTemp, target.FullTemp);
        WriteIfChanged((byte)(b + 3), current.StartPwm, target.StartPwm);
        WriteIfChanged((byte)(b + 4), current.Slope, target.Slope);
        WriteIfChanged((byte)(b + 5), current.Hysteresis, target.Hysteresis);
        WriteIfChanged(ControlRegisters[target.Index], current.Control, target.Control);
        return ReadChannel(target.Index);
    }

    /// <summary>Registers written so far (each one read back), for the log.</summary>
    public int RegistersWritten { get; private set; }

    /// <summary>
    /// Writes the curve registers of one output (temperatures, start duty, slope, hysteresis, then the control
    /// register) and reads everything back. With <paramref name="verify"/> a register that doesn't read back what was
    /// written throws; without it the caller compares the returned read-back itself (for probing which registers
    /// read back a live value instead of the stored one).
    /// </summary>
    public SmartGuardianChannel WriteChannel(SmartGuardianChannel target, bool verify = true)
    {
        int index = target.Index;
        byte b = BlockBases[index];
        Write(b, target.OffTemp, verify);
        Write((byte)(b + 1), target.StartTemp, verify);
        Write((byte)(b + 2), target.FullTemp, verify);
        Write((byte)(b + 3), target.StartPwm, verify);
        Write((byte)(b + 4), target.Slope, verify);
        Write((byte)(b + 5), target.Hysteresis, verify);
        Write(ControlRegisters[index], target.Control, verify);
        return ReadChannel(index);
    }

    public void Dispose()
    {
        _module.Dispose();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }

    private byte Read(byte register)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            _module.Execute("ioctl_pio_outb", [_indexPort, register], 0);
            byte value = (byte)_module.Execute("ioctl_pio_inb", [_dataPort], 1)[0];
            // If the BIOS moved the index in between, the value belongs to another register: try again.
            if ((byte)_module.Execute("ioctl_pio_inb", [_indexPort], 1)[0] == register)
                return value;
        }

        throw new IOException($"registrador 0x{register:X2}: o índice mudou durante a leitura três vezes seguidas");
    }

    private void WriteIfChanged(byte register, byte current, byte value)
    {
        if (current != value)
            Write(register, value, verify: true);
    }

    private void Write(byte register, byte value, bool verify)
    {
        RegistersWritten++;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            _module.Execute("ioctl_pio_outb", [_indexPort, register], 0);
            // The BIOS moved the index after we set it: the data write would land on its register. Try again.
            if ((byte)_module.Execute("ioctl_pio_inb", [_indexPort], 1)[0] != register)
                continue;
            _module.Execute("ioctl_pio_outb", [_dataPort, value], 0);
            if (!verify || Read(register) == value)
                return;
        }

        throw new IOException($"registrador 0x{register:X2}: não foi possível gravar 0x{value:X2}");
    }

    private static Mutex OpenMutex()
    {
        try
        {
            return new Mutex(false, IsaBusMutexName);
        }
        catch (UnauthorizedAccessException)
        {
            return Mutex.OpenExisting(IsaBusMutexName);
        }
    }
}

/// <summary>
/// Minimal PawnIO client: loads one module into its own handle and runs its functions, throwing on any failure.
/// (LibreHardwareMonitor's own wrapper is internal and returns zeros when a call fails, which would be read as a valid
/// register value.)
/// </summary>
internal sealed class PawnIoModule : IDisposable
{
    private const uint DeviceType = 41394u << 16;
    private const uint LoadBinary = DeviceType | (0x821 << 2);
    private const uint ExecuteFunction = DeviceType | (0x841 << 2);
    private const int NameLength = 32;

    private readonly SafeFileHandle _handle;

    private PawnIoModule(SafeFileHandle handle) => _handle = handle;

    public int Operations { get; private set; }

    public static PawnIoModule Load(System.Reflection.Assembly assembly, string resource)
    {
        using Stream stream = assembly.GetManifestResourceStream(resource)
                              ?? throw new FileNotFoundException($"módulo PawnIO {resource} não encontrado no LibreHardwareMonitor");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        byte[] binary = memory.ToArray();

        SafeFileHandle handle = CreateFile(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "não foi possível abrir o PawnIO (precisa de administrador)");

        if (!DeviceIoControl(handle, LoadBinary, binary, binary.Length, null, 0, out _, IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "o PawnIO recusou o módulo LpcIO");
        }

        return new PawnIoModule(handle);
    }

    public long[] Execute(string function, long[] input, int outputCount)
    {
        byte[] request = new byte[NameLength + input.Length * sizeof(long)];
        Encoding.ASCII.GetBytes(function, 0, Math.Min(function.Length, NameLength - 1), request, 0);
        Buffer.BlockCopy(input, 0, request, NameLength, input.Length * sizeof(long));
        byte[] response = new byte[outputCount * sizeof(long)];

        Operations++;
        if (!DeviceIoControl(_handle, ExecuteFunction, request, request.Length, response, response.Length, out int returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"PawnIO {function} falhou");
        if (returned < response.Length)
            throw new IOException($"PawnIO {function} devolveu {returned} de {response.Length} bytes");

        long[] output = new long[outputCount];
        Buffer.BlockCopy(response, 0, output, 0, response.Length);
        return output;
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition,
                                                    uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output,
                                               int outputSize, out int returned, IntPtr overlapped);
}
