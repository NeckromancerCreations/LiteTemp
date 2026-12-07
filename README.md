# LiteTemp

A tiny always on top temperature readout for Windows. One small exe, no installer.

## What it shows

* CPU temperature (AMD Ryzen family 17h and newer, and Intel), with per CCD readings on supported Ryzen chips
* NVIDIA and AMD GPU temperature, plus hotspot on AMD cards that report it
* NVMe, SATA and USB drive temperatures. Sleeping hard drives are left asleep.

## CPU temperature needs PawnIO

Windows does not let a normal program read CPU sensors, so LiteTemp uses the free PawnIO driver. If it is missing, LiteTemp shows an **Install PawnIO for CPU temp** button under the CPU row. The button runs winget (or opens pawnio.eu if winget is not available). The temperature appears a few seconds after the install finishes. If it does not, restart LiteTemp or the PC.

To install it yourself:

```
winget install -e --id namazso.PawnIO
```

GPU and drive temperatures work without it.

## Using it

Run `LiteTemp.exe` and accept the administrator prompt. Drag the window to move it. Right click it, or the tray icon, for:

* Always on top
* Fahrenheit
* Refresh rate and opacity
* Show drives
* Start with Windows
* Save drive report

## Building

With the .NET Framework compiler that ships with Windows, from this folder:

```
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /platform:x64 /out:LiteTemp.exe /win32manifest:app.manifest /win32icon:res\app.ico /resource:res\AMDFamily17.bin,LiteTemp.AMDFamily17.bin /resource:res\IntelMSR.bin,LiteTemp.IntelMSR.bin LiteTemp.cs Disks.cs
```

## Credits

The `AMDFamily17` and `IntelMSR` modules and the register offsets come from [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL 2.0, see `LICENSE-LibreHardwareMonitor.txt`).

## License

Mozilla Public License 2.0, see `LICENSE`. Copyright (c) 2026 NeckromancerCreations, with parts from LibreHardwareMonitor as credited above.
