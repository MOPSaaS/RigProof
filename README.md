<p align="center">
  <img src="assets/logo.png" width="128" alt="RigProof logo">
</p>

<h1 align="center">RigProof</h1>

<p align="center">A one-click health check for buying second-hand PCs and laptops.</p>

Copy one file to a USB stick, run it on the machine you are about to buy, press **Start test**, and get a verdict (healthy, caution, or problems) with a report that spells out the quirks. No installation and no .NET runtime needed.

![RigProof start screen](docs/screenshot.png)

## What it checks

| Area | Checks |
| --- | --- |
| System | Windows licence, domain, Entra and MDM company locks, placeholder serial numbers, power plan |
| Devices | Device Manager errors |
| History | Blue screens, hardware (WHEA) errors, disk errors, unexpected power loss, cleared logs |
| Storage | SMART for HDD, SATA SSD and NVMe, wear, speed, file integrity, surface sample |
| Memory | Channels, speed, error test, bandwidth |
| CPU | Speed, stability, throttling |
| Graphics | Compute stress and video memory test |
| Battery | Wear against design capacity |
| Connectivity | Bluetooth, Wi-Fi, Ethernet link speed, optional internet probe |
| Audio | Playback and microphone loopback |

Manual tools for the things software cannot judge: screen (dead pixels), keyboard and speaker tests.

## Use it

1. Put `RigProof.exe` on a USB stick. Build it yourself as shown below.
2. On the target machine, plug in the charger and run the exe.
3. Choose Quick, Standard or Thorough, then press **Start test**.
4. Reports are saved in a `Reports` folder next to the exe (HTML and JSON).

Run as administrator for drive health (SMART), the surface scan and some sensors. The app offers to restart itself with those rights.

The exe is not code-signed, so Windows SmartScreen may warn on first run.

Command line: `RigProof.exe --start --profile quick|standard|thorough [--no-internet]`

## What it changes

It writes one temporary file to each drive to time it, then deletes it. Raw disk access is read-only. It does not change the owner's files or settings.

## Privacy

Reports stay on your drive. They include the machine's serial number, so think before sharing one. The optional internet speed check contacts a public test server, and you can switch it off.

## Limits

A pass is a snapshot, not a guarantee. RigProof cannot see faults that only appear after hours of use, physical damage to ports or hinges, or SMART data a seller has reset. Temperatures come from ACPI sensors only, which many desktops do not report. Testing on laptops, AMD and Intel graphics and ARM64 is still limited, so bug reports are very welcome.

## Build from source

Requires Windows 10 (2004 or later) or Windows 11, and the .NET 10 SDK.

```powershell
./build.ps1
```

This runs the unit tests and publishes a self-contained `dist/RigProof.exe`.

Headless runner:

```powershell
dotnet run -c Release --project src/RigProof.Cli -- --profile quick --out reports
```

Layout: `src/RigProof.Core` (tests, runner, reports), `src/RigProof.App` (WPF UI), `src/RigProof.Cli`, `tests/`.

## License

[MIT](LICENSE).

## Disclaimer

Provided as is, without warranty. The stress tests load the CPU and graphics card heavily. The authors are not responsible for damage, data loss, or a purchase decision based on a report.

---

Made by [SouthOpsForge](https://southopsforge.com).
