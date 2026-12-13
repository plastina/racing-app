using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;
using RacingMonitor;

// Console prototype: temperatures, fan speeds and voltages through LibreHardwareMonitor + PawnIO.
// Usage: RacingMonitor [--once] [--all] [--superio] [--board <name>] [--ini <path>] [--interval <ms>]
//        RacingMonitor --leds [--led-bus <index>]   (read-only LED MCU probe)
//        RacingMonitor --fan-registers              (one read of the IT8625E fan curve registers)
//        RacingMonitor --fan-test <pwm> <t0> <p0> <t100> [--keep]  (tries a curve on one case fan, then restores it)

bool once = args.Contains("--once");
bool showAll = args.Contains("--all");
string iniPath = Option("--ini") ?? Path.Combine(AppContext.BaseDirectory, "BoardConfig.ini");
int intervalMs = int.TryParse(Option("--interval"), out int ms) ? Math.Max(250, ms) : 1000;

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Contains("--leds"))
{
    Environment.ExitCode = LedMcuProbe.Run(args);
    return;
}

bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
bool hardwareAccess = isAdmin && PawnIo.IsInstalled;
Console.WriteLine($"Administrador: {(isAdmin ? "sim" : "NÃO")}");
Console.WriteLine($"PawnIO instalado: {(PawnIo.IsInstalled ? $"sim ({PawnIo.Version})" : "NÃO")}");
if (!hardwareAccess)
{
    Console.WriteLine("Aviso: sem administrador + PawnIO não há acesso ao Super I/O nem aos MSRs da CPU;");
    Console.WriteLine("       fans/tensões da placa não aparecem e os valores da CPU abaixo NÃO são confiáveis.");
}

if (args.Contains("--fan-registers") || args.Contains("--fan-test"))
{
    if (!hardwareAccess)
    {
        Console.WriteLine("Erro: precisa de administrador e do PawnIO.");
        Environment.ExitCode = 1;
        return;
    }

    Environment.ExitCode = args.Contains("--fan-test") ? FanTest() : FanRegisters();
    return;
}

// The board's Super I/O (ITE IT8625E) is only opened with --superio: the BIOS reads its ACPI thermal zone through
// the same 0xA25/0xA26 ports without any lock, and a colliding access can make it read 127 °C and shut the PC down.
bool superIo = args.Contains("--superio");
if (superIo)
    Console.WriteLine("Aviso: --superio lê o IT8625E pelas mesmas portas que a BIOS usa na zona térmica; use só por pouco tempo.");
else
    Console.WriteLine("Super I/O da placa fechado (use --superio para ler fans e tensões).");

var computer = new Computer
{
    IsMotherboardEnabled = superIo,
    IsCpuEnabled = true,
};
computer.Open();

string boardName = Option("--board") ?? computer.SMBios.Board?.ProductName?.Trim() ?? "";
BoardProfile? profile = BoardProfile.Load(iniPath, boardName);
Console.WriteLine($"Placa: {computer.SMBios.Board?.ManufacturerName} {boardName}" +
                  (profile is null ? " (sem perfil no Config.ini — usando nomes do LHM)" : " (perfil do Config.ini carregado)"));

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

try
{
    do
    {
        var readings = Read(computer, profile, showAll);
        if (!once)
            Console.Clear();
        Print(readings);
        if (!hardwareAccess)
            Console.WriteLine("\n(leituras sem acesso ao hardware — rode como administrador com PawnIO instalado)");
        if (once)
            break;
        Console.WriteLine($"\nAtualizando a cada {intervalMs} ms — Ctrl+C para sair.");
        try { await Task.Delay(intervalMs, cancel.Token); } catch (TaskCanceledException) { }
    }
    while (!cancel.IsCancellationRequested);
}
finally
{
    computer.Close();
}

return;

// One burst of reads: every PWM output's SmartGuardian registers and the six temperature inputs. Nothing is written.
int FanRegisters()
{
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var channels = new List<SmartGuardianChannel>();
    var temperatures = new List<sbyte>();
    var rpms = new List<int>();
    int operations;
    using (Ite8625Session session = Ite8625Session.Open(TimeSpan.FromSeconds(1)))
    {
        for (int i = 0; i < Ite8625Session.ChannelCount; i++)
            channels.Add(session.ReadChannel(i));
        for (int input = 1; input <= 6; input++)
            temperatures.Add(session.ReadTemperature(input));
        for (int fan = 1; fan <= 5; fan++)
            rpms.Add(session.ReadFanRpm(fan));
        operations = session.PortOperations;
    }

    clock.Stop();
    Console.WriteLine($"\nIT8625E lido em {clock.Elapsed.TotalMilliseconds:0.0} ms ({operations} chamadas ao PawnIO).");
    Console.WriteLine("Temperaturas: " + string.Join("  ", temperatures.Select((t, i) => $"TMPIN{i + 1}={t} °C")));
    Console.WriteLine("Fans:         " + string.Join("  ", rpms.Select((r, i) => $"FAN{i + 1}={r} RPM")));
    foreach (SmartGuardianChannel channel in channels)
        Console.WriteLine($"  {channel.Describe()}");
    return 0;
}

// Programs one fan output with a linear curve (the CPU ones only above the BIOS curve), checks the fan's speed follows it, and then writes the
// BIOS values back. Three short bursts, 10 s apart. Usage: --fan-test <pwm 3-5> <start °C> <start %> <100 % at °C> [--keep]
int FanTest()
{
    int i = Array.IndexOf(args, "--fan-test");
    if (args.Length < i + 5 || !int.TryParse(args[i + 1], out int pwm) || !int.TryParse(args[i + 2], out int startTemp) ||
        !float.TryParse(args[i + 3], out float startPercent) || !int.TryParse(args[i + 4], out int fullTemp))
    {
        Console.WriteLine("Uso: --fan-test <pwm 3-5> <temp. inicial °C> <velocidade inicial %> <temp. de 100 % °C> [--keep]");
        return 2;
    }

    // The CPU outputs (PWM1/PWM2) may only be tried with a curve at or above the BIOS's (45 % from 50 °C, 100 % at 80 °C).
    if (pwm is < 1 or > 5 || (pwm <= 2 && (startPercent < 50 || fullTemp > 80)))
    {
        Console.WriteLine("Por segurança: PWM1 a PWM5, e nas fans da CPU (PWM1/PWM2) só curvas acima da BIOS (≥ 50 %, 100 % até 80 °C).");
        return 2;
    }

    if (startTemp < 20 || fullTemp > 85 || fullTemp <= startTemp || startPercent is < 0 or > 100)
    {
        Console.WriteLine("Valores fora do permitido: 20 °C ≤ inicial < 100 % ≤ 85 °C e velocidade de 0 a 100 %.");
        return 2;
    }

    SmartGuardianChannel original, target, actual;
    int rpmBefore, rpmAfter;
    using (Ite8625Session session = Ite8625Session.Open(TimeSpan.FromSeconds(1)))
    {
        original = session.ReadChannel(pwm - 1);
        rpmBefore = session.ReadFanRpm(pwm);
        target = original.WithCurve(1, startTemp, startPercent, (100 - startPercent) / (fullTemp - startTemp), fullTemp);
        actual = session.WriteChanges(original, target);
    }

    Console.WriteLine($"\nAntes:    {original.Describe()}  ·  FAN{pwm} {rpmBefore} RPM");
    Console.WriteLine($"Gravado:  {target.Describe()}");
    Console.WriteLine($"Lido:     {actual.Describe()}");
    Thread.Sleep(TimeSpan.FromSeconds(10));
    sbyte temperature;
    using (Ite8625Session session = Ite8625Session.Open(TimeSpan.FromSeconds(1)))
    {
        rpmAfter = session.ReadFanRpm(pwm);
        temperature = session.ReadTemperature(1);
    }

    Console.WriteLine($"10 s depois: FAN{pwm} {rpmAfter} RPM com TMPIN1 = {temperature} °C " +
                      $"(a curva pede {target.PercentAt(temperature):0} %)");
    if (args.Contains("--keep"))
    {
        Console.WriteLine("Curva mantida (--keep). A BIOS volta a dela no próximo boot.");
        return 0;
    }

    int rpmRestored;
    using (Ite8625Session session = Ite8625Session.Open(TimeSpan.FromSeconds(1)))
    {
        SmartGuardianChannel back = session.WriteChanges(session.ReadChannel(pwm - 1), original);
        Console.WriteLine($"Devolvido: {back.Describe()}{(back == original ? "" : "  ATENÇÃO: diferente do original")}");
    }

    Thread.Sleep(TimeSpan.FromSeconds(10));
    using (Ite8625Session session = Ite8625Session.Open(TimeSpan.FromSeconds(1)))
        rpmRestored = session.ReadFanRpm(pwm);
    Console.WriteLine($"10 s depois: FAN{pwm} {rpmRestored} RPM (configuração da BIOS)");
    return 0;
}

string? Option(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static List<Reading> Read(Computer computer, BoardProfile? profile, bool showAll)
{
    var readings = new List<Reading>();
    foreach (IHardware hardware in computer.Hardware)
    {
        hardware.Update();
        foreach (IHardware sub in hardware.SubHardware)
        {
            sub.Update();
            bool isSuperIo = sub.HardwareType == HardwareType.SuperIO;
            foreach (ISensor sensor in sub.Sensors)
                Add(readings, sub.Name, sensor, isSuperIo ? profile : null, showAll);
        }

        foreach (ISensor sensor in hardware.Sensors)
            Add(readings, hardware.Name, sensor, null, showAll);
    }

    return readings;
}

static void Add(List<Reading> readings, string source, ISensor sensor, BoardProfile? profile, bool showAll)
{
    if (sensor.SensorType is not (SensorType.Temperature or SensorType.Fan or SensorType.Voltage or SensorType.Control))
        return;

    string? boardLabel = sensor.SensorType switch
    {
        SensorType.Temperature => profile?.Temperature(sensor.Index),
        SensorType.Fan => profile?.Fan(sensor.Index),
        SensorType.Voltage => profile?.Voltage(sensor.Index),
        _ => null,
    };

    // With a board profile, only show the channels BIOSTAR actually wired up (unless --all).
    if (profile is not null && boardLabel is null && sensor.SensorType != SensorType.Control && !showAll)
        return;

    float? value = sensor.Value;
    string note = "";
    if (value is not null && sensor.SensorType == SensorType.Voltage && profile?.VoltageScale(sensor.Index) is double scale)
    {
        note = $"pino {value:0.000} V × {scale:0.###}";
        value = (float)(value.Value * scale);
    }

    readings.Add(new Reading(source, sensor.SensorType, boardLabel ?? sensor.Name, value, note));
}

static void Print(List<Reading> readings)
{
    foreach (var group in readings.GroupBy(r => r.Type).OrderBy(g => g.Key))
    {
        Console.WriteLine($"\n== {Title(group.Key)}");
        foreach (Reading r in group)
        {
            string value = r.Value is null ? "—" : $"{r.Value.Value.ToString(Format(r.Type))} {Unit(r.Type)}";
            Console.WriteLine($"  {r.Label,-28} {value,12}   [{r.Source}] {r.Note}");
        }
    }

    if (readings.Count == 0)
        Console.WriteLine("\nNenhum sensor encontrado.");
}

static string Title(SensorType type) => type switch
{
    SensorType.Temperature => "Temperaturas",
    SensorType.Fan => "Fans",
    SensorType.Control => "Controle de fan (PWM)",
    SensorType.Voltage => "Tensões",
    _ => type.ToString(),
};

static string Unit(SensorType type) => type switch
{
    SensorType.Temperature => "°C",
    SensorType.Fan => "RPM",
    SensorType.Control => "%",
    SensorType.Voltage => "V",
    _ => "",
};

static string Format(SensorType type) => type == SensorType.Voltage ? "0.000" : "0";

internal sealed record Reading(string Source, SensorType Type, string Label, float? Value, string Note);
