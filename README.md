# racing-app

A custom replacement for BIOSTAR's **RACING GT EVO** utility for the BIOSTAR B450GT motherboard.
It works without the vendor's `BS_RVSIO64.sys` driver, using
[LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) 0.9.6 with the
[PawnIO](https://pawnio.eu) driver instead.

## Projects

| Project | Description |
|---|---|
| [`RacingApp`](RacingApp) | WPF app ("Racing Studio"): live monitoring of board temperatures, fans and voltages, fan speed control (fixed or temperature curve), plus control of the 5V ARGB LED header (colors and effects). |
| [`RacingMonitor`](RacingMonitor) | Read-only console prototype, probing tools and the LED protocol documentation ([docs/LED_PROTOCOL.md](RacingMonitor/docs/LED_PROTOCOL.md)). |

## Board Super I/O is off by default

On the BIOSTAR B450GT the BIOS reads its ACPI thermal zone (`\_TZ.THRM`, `_CRT` = 400 K) from the ITE IT8625E through
the index/data ports 0xA25/0xA26, in two steps and without any lock. Any program that polls the same chip can move
the index between those two steps; if the register the BIOS then reads holds 0x7F, it reports 127 °C and Windows does
an emergency thermal shutdown (Kernel-Power 86) on a cold PC. The global ISA bus mutex doesn't help, since the BIOS
ignores it.

So the app and `RacingMonitor` never poll the Super I/O unless asked to: the CPU temperature comes from the AMD sensor
(Tctl over SMN) and the LEDs keep working (they use the SMBus). To read board fans and voltages every second anyway,
start the app with `--superio` (or create the file `%APPDATA%\RacingStudio\superio`), or run `RacingMonitor --superio`,
knowing the risk above. HWiNFO and BIOSTAR Racing GT EVO poll the same chip too.

### Fan control through the chip's own curve

Without `--superio` the fan tab still works, but differently: each header's setting is written into the IT8625E's
automatic fan control (SmartGuardian) in one burst of a few milliseconds, when the app starts with a saved curve, on
Apply and after resuming from sleep. The chip then runs the curve by itself, with the app open or closed, until the
next boot (the app writes it again when it starts). Every curve reaches 100 % at or below 85 °C; a fixed speed holds
up to 70 °C and then ramps up. Curves follow the chip's own temperature inputs (TMPIN1 = CPU, TMPIN3 = system), there
are no live RPM readings, and "BIOS" writes back the values the BIOS had programmed (kept in
`%APPDATA%\RacingStudio\fan-chip.json`). Register layout from the Linux `it87` driver, checked on the board:
`RacingMonitor --fan-registers` reads it once, and `RacingMonitor --fan-test <pwm> <t0> <p0> <t100>` tries a curve on
one header for 10 s, compares the RPM and restores the BIOS values.

## Download

Grab `RacingStudio.exe` from the [latest release](https://github.com/plastina/racing-app/releases/latest). It is a
single self-contained file (no .NET install needed). It checks for a newer release every time it starts and, if
you accept, replaces itself (after checking the published SHA-256) and restarts.

Every push to `main` that touches the app publishes a new release
([`.github/workflows/ci.yml`](.github/workflows/ci.yml)). The version is `<version.txt>.<run number>`; edit
[`version.txt`](version.txt) to move to 0.2, 1.0 and so on.

## Requirements

- Windows; the .NET 8 SDK only to build from source
- PawnIO installed: `winget install --id namazso.PawnIO --exact --source winget`
- Administrator privileges (the app manifest requests elevation)

## Build and run

```powershell
dotnet build REA.sln -c Release
.\RacingApp\bin\Release\net8.0-windows\win-x64\RacingApp.exe
```

See each project's README for details (currently written in Portuguese).

## Disclaimer

This writes to hardware controllers over SMBus. Use at your own risk.
