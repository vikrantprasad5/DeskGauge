# DeskGauge

A Windows 7 style desktop gadget for Windows 11: live hardware readings on a glass panel that sits on your desktop, behind your other windows.

<img src="docs/preview.png" width="296" alt="DeskGauge showing CPU and GPU gauges, temperatures, memory, network, disk, fans and top processes">

*Preview rendered with made-up values.*

## What it shows

- CPU and GPU load, temperature, power and clock speed
- One minute of load history, ten minutes of temperature history, and the peak temperature
- RAM and VRAM use
- Network speed, disk speed and free space
- Fan speeds
- The programs using the most CPU and RAM

It can also alert you when the CPU or GPU stays hot for 10 seconds.

## Requirements

- Windows 11, 64-bit
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build it
- An NVIDIA graphics card for the GPU readings
- The [PawnIO](https://pawnio.eu) driver and admin rights for CPU temperature, CPU power and clocks, and motherboard fan speeds. Everything else works without them.

Developed and tested on one PC (Intel Core i5-14600KF, GeForce RTX 5070, MSI B760M). Sensor names vary between motherboards, so fans may differ on yours.

## Build and run

```powershell
dotnet publish DeskGauge.csproj -c Release -o app
.\app\DeskGauge.exe
```

## Install with CPU temperature

Install PawnIO, build as above, then run this from PowerShell **as administrator**:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This copies the app to `C:\Program Files\DeskGauge` and registers a scheduled task named `DeskGauge`, which starts it with admin rights without a prompt each time. Start it from `C:\Program Files\DeskGauge\DeskGauge.exe`.

To uninstall, untick **Start with Windows**, exit the widget, then delete that folder and the scheduled task.

## Using it

- **Drag** to move it. **Right-click** for sections, opacity, keep on top, lock, alerts and start with Windows.
- **Click the tray icon** to toggle keep on top.
- Alert limits are `CpuHotAt` and `GpuHotAt` in `settings.json`, next to the installed app. Exit the widget before editing.

## Troubleshooting

`DeskGauge.exe --dump sensors.txt` writes one reading and the sensors it found. Run it as administrator to include the CPU and motherboard. The file lists running program names, so check it before sharing.

## Credits

Uses [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL 2.0) for CPU and motherboard sensors.

## License

[MIT](LICENSE)
