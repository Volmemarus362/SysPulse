# SysPulse

[Русский](README.md) · [English](README.en.md) · [简体中文](README.zh.md)

**A local Windows monitoring widget and unified control center.** SysPulse stays visible over games without injecting DLLs, supports multiple monitors, NVIDIA/AMD/Intel telemetry, CPU/RAM/disk metrics, FPS and frame times through PresentMon, wireless HID battery levels, graphics fan control, screenshots-friendly themes, game profiles and optional history/reports.

> **Anti-cheat note:** SysPulse does not inject into games. FPS/frame times come from Windows ETW via Intel PresentMon; hardware access uses LibreHardwareMonitor/PawnIO. This reduces incompatibility risks but does not guarantee anti-cheat approval — every vendor decides which drivers it allows.

## SysPulse 3.1.2

- **Attack Shark X11 / X6 battery level:** read-only background HID listener for the 2.4 GHz receiver (`1D57:FA60`) and USB cable mode (`1D57:FA55`). Parses the mouse's own five-byte battery events, reports discharging / charging / fully charged and keeps the last valid reading while the mouse sleeps. No vendor commands are sent to the device.
- **Control Center button in the compact strip:** the four-tile button now sits in the compact header as well; FPS, GPU, CPU and HID battery still fit at the minimum 340×40 DIP size.
- **Previous 3.1.1 highlights:** refreshed widget header, Aurora unified settings, potato mode, cleaner gaming-session filtering and the LAN firewall rule for the phone dashboard.

## SysPulse 3.1 features

- **Potato mode** in Quick Settings: a lightweight profile that keeps FPS, CPU/GPU load and temperature, and disables RAM, disk, network and process polling. Turn it off to restore your previous metric selection.
- **Control Center button** in the full widget header; the compact strip stays unchanged.
- **Fully custom Control Center window** with its own draggable title bar, minimize, maximize and close controls instead of the standard Windows chrome.
- **One native control center**: live overview, charts/history, processes, gaming sessions and reports, GPU/hardware fans with automatic fail-safe fan control, HID batteries, web panel/profiles and settings.
- **10 interface languages**, 6 vertical and 6 horizontal themes, themes adapting to window size, multi-device HID battery indicators, GPU hotspot telemetry when the driver exposes it.
- **Privacy by default**: history, ping, notifications, web server and game profiles are opt-in/local; no ads or telemetry.

## Requirements and quick start

- Windows 10/11 x64. Download `SysPulse-Setup-<version>.exe` or `SysPulse-<version>-win-x64.zip` from [Releases](https://github.com/Volmemarus362/SysPulse/releases) and verify SHA-256 against `SHA256SUMS.txt`.
- Portable ZIP: extract the whole archive, run `SysPulse.exe`. Windows SmartScreen may warn because the project has no Authenticode certificate; verify the checksum and source before allowing it.
- For CPU/motherboard/SSD temperatures and FPS install/start the sensor helper when prompted. Admin access is not required for basic CPU load, RAM, GPU load and generic disk activity.

## Build from source

```powershell
git clone https://github.com/Volmemarus362/SysPulse.git
cd SysPulse
dotnet build .\SysPulse.csproj -c Release
dotnet run --project .\SysPulse.csproj -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-release.ps1
```

The packaging script publishes a self-contained `win-x64` build to `publish\`, creates archives and checksums in `dist\`, and builds the Inno Setup installer when ISCC is available. `publish\`, `dist\`, `bin\`, `obj\` and `.uitest\` are not committed.

## Safety, updates and privacy

- Optional update check reads public GitHub Releases; updates install only when a release installer and matching SHA-256 are available, and may still show SmartScreen for unsigned binaries. SysPulse does not bypass Windows security warnings.
- Fan control uses NVIDIA NVML or supported LibreHardwareMonitor controls; firmware auto mode resumes on exit, lost control, or critical temperature. Motherboard/CPU control depends on the detected controller and may be unavailable.
- See [SECURITY.md](SECURITY.md), [PRIVACY.md](PRIVACY.md) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Third-party components include .NET, LibreHardwareMonitor, PresentMon and PawnIO under their respective licenses.

[License: MIT](LICENSE) · [Changelog](CHANGELOG.md) · [Release notes](RELEASE_NOTES.md)
