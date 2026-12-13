using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RacingMonitor;

namespace RacingApp;

/// <summary>
/// Fan control without polling the Super I/O: each header's curve is written into the IT8625E's own automatic control
/// (SmartGuardian) in one short burst, when the app starts with a saved curve, on Apply and after resuming from sleep.
/// From then on the chip runs the curve by itself, also with the app closed, until the BIOS reprograms it on the next
/// boot. The BIOS reads its thermal zone through the same index/data ports without a lock, so a few hundred
/// microseconds of access per boot replace LibreHardwareMonitor's access every second.
/// <para>The BIOS values are kept in <c>fan-chip.json</c> so "BIOS" can put them back: whenever the chip doesn't hold
/// what the app last wrote (a reboot, or a resume where the BIOS reprogrammed it), what it holds is the BIOS's.</para>
/// </summary>
public sealed class HardwareFanCurves
{
    /// <summary>Every curve the app writes reaches 100 % at or below this TMPIN temperature, enforced by the chip.</summary>
    public const int MaxFullTemperature = 85;

    /// <summary>A fixed speed holds until here, then ramps to 100 % at <see cref="MaxFullTemperature"/>.</summary>
    public const int FixedRampStart = 70;

    /// <summary>Temperature sources the chip can follow (its own inputs, labelled as in BIOSTAR's Config.ini).</summary>
    public static IReadOnlyList<TemperatureSource> Sources { get; } =
    [
        new("tmpin1", "CPU (sensor da placa)"),
        new("tmpin3", "Sistema (sensor da placa)"),
    ];

    private static readonly string StatePath = Path.Combine(LightingSettings.FolderPath, "fan-chip.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _sync = new();

    public HardwareFanCurves(IReadOnlyList<FanChannel> channels) => Channels = channels;

    public IReadOnlyList<FanChannel> Channels { get; }

    /// <summary>The BIOS's own values per output, once the chip has been read.</summary>
    public IReadOnlyDictionary<int, SmartGuardianChannel> Bios { get; private set; } = new Dictionary<int, SmartGuardianChannel>();

    /// <summary>What the chip holds per output after the last burst.</summary>
    public IReadOnlyDictionary<int, SmartGuardianChannel> Programmed { get; private set; } = new Dictionary<int, SmartGuardianChannel>();

    /// <summary>
    /// Writes every header's curve in one burst (only the registers that change) and returns the number of registers
    /// written. If a write fails, the BIOS values are written back before the exception propagates. Blocking: call it off
    /// the UI thread.
    /// </summary>
    public int Apply(IEnumerable<FanSettings> settings)
    {
        if (HardwareSafety.ReadOnly || HardwareSafety.NoFans)
            throw new InvalidOperationException("diagnóstico ativo: o app não escreve nas fans");

        Dictionary<int, FanSettings> byIndex = settings.GroupBy(s => s.Index).ToDictionary(g => g.Key, g => g.Last());
        lock (_sync)
        {
            var clock = Stopwatch.StartNew();
            using Ite8625Session session = Ite8625Session.Open(TimeSpan.FromSeconds(2));
            Dictionary<int, SmartGuardianChannel> current = Channels.ToDictionary(c => c.Index, c => session.ReadChannel(c.Index));

            ChipState? saved = LoadState();
            bool ours = saved?.Programmed is { } programmed && Channels.All(c =>
                programmed.FirstOrDefault(p => p.Index == c.Index) is { } p && p == current[c.Index]);
            Dictionary<int, SmartGuardianChannel> bios = ours && saved!.Bios is { } savedBios
                ? Channels.ToDictionary(c => c.Index, c => savedBios.FirstOrDefault(b => b.Index == c.Index) ?? current[c.Index])
                : current;
            if (!ours)
            {
                // Saved before anything is written, so a crash halfway still knows what to restore.
                SaveState(new ChipState(bios.Values.ToList(), null));
                HardwareLog.Event("Curvas da BIOS lidas do IT8625E: " + string.Join(" | ", bios.Values.Select(b => b.Describe())));
            }

            Bios = bios;
            var result = new Dictionary<int, SmartGuardianChannel>();
            try
            {
                foreach (FanChannel channel in Channels)
                {
                    byIndex.TryGetValue(channel.Index, out FanSettings? s);
                    SmartGuardianChannel target = Target(bios[channel.Index], s, channel.IsCpu);
                    SmartGuardianChannel actual = session.WriteChanges(current[channel.Index], target);
                    if (actual != target)
                        throw new IOException($"PWM{channel.Index + 1} leu de volta diferente do gravado: {actual.Describe()}");
                    result[channel.Index] = actual;
                }
            }
            catch (Exception ex)
            {
                HardwareLog.Event($"Falha ao gravar as curvas no IT8625E ({ex.Message}); devolvendo as da BIOS");
                foreach (FanChannel channel in Channels)
                {
                    try
                    {
                        session.WriteChanges(session.ReadChannel(channel.Index), bios[channel.Index]);
                    }
                    catch (Exception restoreEx)
                    {
                        HardwareLog.Event($"PWM{channel.Index + 1}: não deu para devolver a curva da BIOS: {restoreEx.Message}");
                    }
                }

                Programmed = new Dictionary<int, SmartGuardianChannel>();
                SaveState(new ChipState(bios.Values.ToList(), null));
                throw;
            }

            Programmed = result;
            SaveState(new ChipState(bios.Values.ToList(), result.Values.ToList()));
            HardwareLog.Event($"Curvas gravadas no IT8625E: {session.RegistersWritten} registrador(es), " +
                              $"{session.PortOperations} chamadas ao PawnIO em {clock.Elapsed.TotalMilliseconds:0.0} ms | " +
                              string.Join(" | ", result.Values.Select(r => r.Describe())));
            return session.RegistersWritten;
        }
    }

    /// <summary>The chip values for one header: the BIOS's for <see cref="FanMode.Bios"/>, otherwise a curve built from them.</summary>
    public static SmartGuardianChannel Target(SmartGuardianChannel bios, FanSettings? s, bool isCpu)
    {
        if (s is null || s.Mode == FanMode.Bios)
            return bios;

        float minimum = isCpu ? FanController.MinCpuPercent : 0;
        int input = s.SourceKey == "tmpin3" ? 3 : 1;
        if (s.Mode == FanMode.Fixed)
        {
            float percent = Math.Clamp(s.FixedPercent, minimum, 100);
            return bios.WithCurve(input, FixedRampStart, percent, (100 - percent) / (MaxFullTemperature - FixedRampStart),
                                  MaxFullTemperature);
        }

        int start = (int)Math.Clamp(MathF.Round(s.TempLow), 0, MaxFullTemperature - 1);
        float startPercent = Math.Clamp(s.PercentLow, minimum, 100);
        float highPercent = Math.Clamp(s.PercentHigh, startPercent, 100);
        float slope = s.TempHigh > s.TempLow ? (highPercent - startPercent) / (s.TempHigh - s.TempLow) : 0;
        // The chip goes straight to 100 % at the full-speed temperature: where the slope gets there, capped at 85 °C.
        int full = slope > 0
            ? (int)Math.Clamp(MathF.Ceiling(start + (100 - startPercent) / slope), start + 1, MaxFullTemperature)
            : MaxFullTemperature;
        return bios.WithCurve(input, start, startPercent, slope, full);
    }

    private static ChipState? LoadState()
    {
        try
        {
            return File.Exists(StatePath) ? JsonSerializer.Deserialize<ChipState>(File.ReadAllText(StatePath)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void SaveState(ChipState state)
    {
        try
        {
            Directory.CreateDirectory(LightingSettings.FolderPath);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HardwareLog.Event($"Não deu para salvar {StatePath}: {ex.Message}");
        }
    }

    public sealed record ChipState(List<SmartGuardianChannel>? Bios, List<SmartGuardianChannel>? Programmed);
}
