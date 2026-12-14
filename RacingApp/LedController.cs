using System.Diagnostics;
using RAMSPDToolkit.I2CSMBus;

namespace RacingApp;

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Lerp(Rgb a, Rgb b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new Rgb((byte)Math.Round(a.R + (b.R - a.R) * t),
                       (byte)Math.Round(a.G + (b.G - a.G) * t),
                       (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    public Rgb Scale(double factor) => Lerp(new Rgb(0, 0, 0), this, factor);

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

public sealed record LedState(bool Enabled, byte Mode, Rgb Color, byte Speed);

/// <summary>
/// 5V effect as used by RCGTII's effect buttons; the register value is 0x80 | <see cref="Code"/>.
/// <see cref="RamMode"/> is the closest ENE DRAM mode, used when the memories follow the board.
/// </summary>
public sealed record LedEffect(string Name, byte Code, byte RamMode)
{
    // Codes from the RACING GT EVO click handlers (Img_P4_S_xx_*). Music (10) needs audio input and is left out.
    public static readonly IReadOnlyList<LedEffect> All = new LedEffect[]
    {
        new("Estático", 9, 1), new("Respiração", 7, 2), new("Piscar", 8, 3), new("Arco-íris", 5, 5), new("Onda", 3, 11),
        new("Meteoro", 1, 9), new("Relâmpago", 2, 10), new("Céu estrelado", 4, 6), new("Aurora", 6, 4),
    };

    public byte RegisterValue => (byte)(0x80 | Code);

    public override string ToString() => Name;
}

/// <summary>
/// 5V ARGB header of the BIOSTAR B450GT LED MCU (SMBus 0x30 on the AMD auxiliary bus), as confirmed on hardware:
/// colour in 0xA7/0xA8/0xA9, mode in 0xA6 and effect speed in 0xAB take effect after writing 0x01 to 0xA4.
/// See RacingMonitor/docs/LED_PROTOCOL.md. Only those registers are ever written.
/// The MCU occasionally refuses a single transaction (about 1 in 1000, on any register, failing in the normal
/// transaction time), so every transaction is repeated after a short pause when that happens (<see cref="SmbusOperation"/>):
/// each one writes a byte to a register or reads one, which is safe to do twice.
/// </summary>
public sealed class LedController
{
    private const byte Address = 0x30;
    private const byte EnableRegister = 0xA5;   // bit 7 = header on
    private const byte ModeRegister = 0xA6;     // 0x80 | mode
    private const byte RedRegister = 0xA7;      // then G = 0xA8, B = 0xA9
    private const byte ApplyRegister = 0xA4;
    private const byte SpeedRegister = 0xAB;    // 1..255 as RCGTII's speed slider writes it; smaller = faster

    private readonly SMBusInterface _bus;
    private readonly object _gate;
    private byte[]? _lastFrame;

    public LedController(SMBusInterface bus, object gate)
    {
        _bus = bus;
        _gate = gate;
    }

    /// <summary>Reads the current 5V state, or null when the MCU does not answer.</summary>
    public LedState? ReadState()
    {
        lock (_gate)
        {
            // Same rule as the writes: the six reads form one snapshot, so no other program may touch the bus between
            // them (HWiNFO polls this controller too).
            using IDisposable? hold = HardwareSafety.HoldSmbus("ler o LED da placa");
            if (hold is null)
                return null;

            var op = new SmbusOperation();
            int enable = Read(op, EnableRegister);
            int mode = Read(op, ModeRegister);
            int speed = Read(op, SpeedRegister);
            Rgb? color = ReadColor(op);
            if (enable < 0 || mode < 0 || speed < 0 || color is null)
                return null;

            return new LedState((enable & 0x80) != 0, (byte)mode, color.Value, (byte)speed);
        }
    }

    /// <summary>
    /// Writes the colour, the raw mode register value (0x80 | effect code) and the speed register value, applies
    /// them and returns true when all of them read back unchanged.
    /// </summary>
    public bool Apply(Rgb color, byte modeRegisterValue, byte speed)
    {
        if (HardwareSafety.ReadOnly)
            return false;

        lock (_gate)
        {
            using IDisposable? hold = HardwareSafety.HoldSmbus("aplicar LED da placa");
            if (hold is null)
                return false;

            var clock = Stopwatch.StartNew();
            var op = new SmbusOperation();
            bool ok = ApplyLocked(op, color, modeRegisterValue, speed);
            HardwareLog.Write("placa SMBus-aux", Address, "A7-A9,A6,AB,A4", $"{color} modo=0x{modeRegisterValue:X2} vel=0x{speed:X2}", ok, clock.Elapsed, op);
            return ok;
        }
    }

    private bool ApplyLocked(SmbusOperation op, Rgb color, byte modeRegisterValue, byte speed)
    {
        _lastFrame = null;
        byte[] bytes = { color.R, color.G, color.B };
        for (int i = 0; i < bytes.Length; i++)
        {
            if (Write(op, (byte)(RedRegister + i), bytes[i]) < 0)
                return false;
        }

        if (Write(op, ModeRegister, modeRegisterValue) < 0)
            return false;

        if (Write(op, SpeedRegister, speed) < 0)
            return false;

        if (Write(op, ApplyRegister, 0x01) < 0)
            return false;

        return ReadColor(op) == color
               && Read(op, ModeRegister) == modeRegisterValue
               && Read(op, SpeedRegister) == speed;
    }

    /// <summary>
    /// Per-frame colour update for software effects: writes only the colour bytes that changed since the last
    /// frame, then applies. No read-back, to keep the SMBus traffic low. The header must already be in the
    /// static mode (see <see cref="Apply"/>).
    /// </summary>
    public bool WriteFrame(Rgb color)
    {
        if (HardwareSafety.ReadOnly)
            return false;

        byte[] bytes = { color.R, color.G, color.B };
        lock (_gate)
        {
            if (_lastFrame is not null && _lastFrame.AsSpan().SequenceEqual(bytes))
                return true;

            using IDisposable? hold = HardwareSafety.HoldSmbus("quadro do LED da placa");
            if (hold is null)
                return false;

            var clock = Stopwatch.StartNew();
            var op = new SmbusOperation();
            bool ok = WriteFrameLocked(op, bytes);
            HardwareLog.Write("placa SMBus-aux", Address, "A7-A9,A4", color.ToString(), ok, clock.Elapsed, op);
            return ok;
        }
    }

    private bool WriteFrameLocked(SmbusOperation op, byte[] bytes)
    {
        bool changed = false;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (_lastFrame is not null && _lastFrame[i] == bytes[i])
                continue;
            if (Write(op, (byte)(RedRegister + i), bytes[i]) < 0)
            {
                _lastFrame = null;
                return false;
            }

            changed = true;
        }

        if (changed && Write(op, ApplyRegister, 0x01) < 0)
        {
            _lastFrame = null;
            return false;
        }

        _lastFrame = bytes;
        return true;
    }

    private Rgb? ReadColor(SmbusOperation op)
    {
        int r = Read(op, RedRegister);
        int g = Read(op, (byte)(RedRegister + 1));
        int b = Read(op, (byte)(RedRegister + 2));
        return r < 0 || g < 0 || b < 0 ? null : new Rgb((byte)r, (byte)g, (byte)b);
    }

    private int Write(SmbusOperation op, byte register, byte value) =>
        op.Transaction(register, () => _bus.i2c_smbus_write_byte_data(Address, register, value));

    private int Read(SmbusOperation op, byte register) =>
        op.Transaction(register, () => _bus.i2c_smbus_read_byte_data(Address, register));
}
