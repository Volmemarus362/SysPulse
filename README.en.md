# PulseEye

[Русский](README.md) · [English](README.en.md) · [简体中文](README.zh.md)

**A local Windows monitoring widget and unified control center.** PulseEye stays visible over games without injecting DLLs, supports multiple monitors, NVIDIA/AMD/Intel telemetry, CPU/RAM/disk metrics, FPS and frame times through PresentMon, wireless HID battery levels, graphics fan control, screenshots-friendly themes, game profiles and optional history/reports.

> **Anti-cheat note:** PulseEye does not inject into games. FPS/frame times come from Windows ETW via Intel PresentMon; hardware access uses LibreHardwareMonitor/PawnIO. This reduces incompatibility risks but does not guarantee anti-cheat approval — every vendor decides which drivers it allows.

### PulseEye 4.0.0 highlights

- **Visual refresh.** A vector mark (blue rounded square, white eye, amber ECG) in the header of every theme, the compact strip and the taskbar mini-strip, plus updated icons for the exe, installer, tray and shortcuts. The palette adapts to each theme (Obsidian, Ember, Paper and others).
- **Header and compact strip.** The subtitle under the title no longer collides with the clock and HID battery row and gracefully shortens to the design name with the hotkey hint on narrow windows. The compact strip gains a battery button: without the HID battery it can shrink to 320 DIP, with it the minimum stays 400 DIP.
- **Taskbar mini-strip** now accounts for the centred Windows 11 app group and reduces its height when space is tight instead of covering app buttons.
- **Bug fixes.** The settings profile is chosen by its last-save stamp (`SavedAtUtc`) and pinned to `%APPDATA%\PulseEye` after a Windows restart; autostart survives reboots (see 3.1.7). Data from previous versions is picked up automatically on first launch.
- **Verified with 642/642 feature tests** (the Run-key removal check is skipped only in a sandbox without HKCU\Run access), offline UpdaterTests for 4.0.0, a Release build and the Inno Setup installer.
### PulseEye 3.1.7 highlights

- **Autostart survives a Windows restart again.** When the app is started by Windows with `--autostart`, or when no settings file exists yet, the autostart state is read from the system and saved instead of being treated as "disabled". The Run entry is removed only on an explicit opt-out (an existing settings file with `AutoStart=false` and a manual launch). A corrupt or unreadable `settings.json` leaves the autostart entry untouched. If 3.1.6 already removed your autostart entry, tick the "Autostart at Windows sign-in" checkbox once after installing 3.1.7.
- **Settings save back to the profile they were loaded from.** `SettingsService.Save` writes to the directory of the loaded profile first (`%APPDATA%\PulseEye`, `%LOCALAPPDATA%\PulseEye`, a portable `data` folder or `PULSEEYE_DATA_DIR`), then falls back to other candidates, so installed and portable copies no longer drift apart.
- **Verified with 632/632 feature tests**, including the autostart decision logic and loading/saving across two profile directories; autostart scenarios reproduced in an isolated profile; Release build, UpdaterTests (version 3.1.7) and the Inno Setup installer.

### PulseEye 3.1.6 highlights

- **Game sessions record only games.** The session filter checks the executable name and path: AmneziaVPN, Argus, HWiNFO, browsers, messengers, launchers, VPN clients and system utilities no longer create records even when launched from a folder named Games. Old noisy reports are hidden from the list.
- **The widget's compact strip keeps its familiar look and never drops the essentials.** FPS, CPU and GPU load and temperatures, HID battery and the clock stay visible as the window narrows; when space runs out, extra HID devices, icons/labels and scale shrink first, not the core metrics. The minimum compact width for Studio themes is 480 DIP. A missing temperature sensor shows a dash instead of 0°.
- **Clock and HID battery are in the header of both widget modes.** The expanded widget gets a second header row with the HID battery and clock; the compact strip keeps the clock and battery. Both can be turned off in settings. Header height is included in window sizing.
- **PID is the last process column.** The order is Process → CPU → RAM → GPU → VRAM → PID; sorting by CPU/RAM/GPU is unchanged.
- **Four taskbar mini-strip styles:** Aurora (glass gradient with stacked metrics), Classic (colour-coded single line with separators), Mono (strict monochrome) and Curves (CPU/GPU mini-charts beside the numbers).
- **Metric switches for the taskbar mini-strip:** CPU, GPU, RAM, Network, Ping, FPS — any or all can be turned off. Defaults: CPU, GPU, RAM, Network, FPS. Controls live in the Web / Profiles tab → TASKBAR, NETWORK AND LAUNCH WITHOUT UAC section next to the taskbar mini-strip switch and apply immediately.
- **Stop tracking a game or program.** In Sessions, the "Stop tracking…" button opens the list of recorded games and ignored apps. Checking a game removes its reports from history and disk, ends its active session and prevents new ones; unchecking resumes tracking. A "Not tracked: …" line appears under the heading.
- **Larger, vertically centred logo in the expanded header** — up to 46 px at normal scale, since the clock and battery row no longer shares its line. The tracking dialog uses a dark title bar.
- **Verified with 627/627 feature tests**, including 28 session-filter checks, 12 session-ignore checks, compact-strip renders (12 themes × widths 480–660) that always contain FPS, CPU/GPU load and temperatures, and 240 taskbar mini-strip renders (4 languages × 4 styles × 5 metric sets × 3 heights); Release build, UpdaterTests and a live isolated-profile run.

### PulseEye 3.1.5 highlights

- **Fan curves now match the selected mode.** Quiet and Game display and regulate the same curves. Max is a 100% straight line, Manual is a flat line at the slider value and updates while the slider moves. Only Custom is mouse-editable; these presets and Auto show read-only previews so clicks cannot change saved points.
- **Back to Auto fully resets the curve.** It restores the original five-point template (35 °C → 25%, 50 °C → 42%, 65 °C → 64%, 75 °C → 84%, 83 °C → 100%) and saves the reset, so an old custom curve does not return after restart.
- **Compact strip keeps HID battery and all three buttons.** Secondary temperatures hide first, then the group scales smoothly. Mouse battery is preferred; keyboard, headset and gamepad rotate when space is available. Clear arrows: up collapses the expanded widget, down expands the strip. The Control Center button works in both modes.
- **Verified with 559/559 feature tests**, visual rendering across 340–660 × 40–60 DIP, and a manual collapse/expand, Control Center and hide/restore walkthrough.

### PulseEye 3.1.2 highlights

- **Attack Shark X11 / X6 battery level:** read-only background HID listener for the 2.4 GHz receiver (`1D57:FA60`) and USB cable mode (`1D57:FA55`). Parses the mouse's own five-byte battery events, reports discharging / charging / fully charged and keeps the last valid reading while the mouse sleeps. No vendor commands are sent to the device.
- **Control Center button in the compact strip:** the four-tile button now sits in the compact header as well; FPS, GPU, CPU and HID battery still fit at the minimum 340×40 DIP size.
- **Previous 3.1.1 highlights:** refreshed widget header, Aurora unified settings, potato mode, cleaner gaming-session filtering and the LAN firewall rule for the phone dashboard.

## PulseEye 3.1 features

- **Potato mode** in Quick Settings: a lightweight profile that keeps FPS, CPU/GPU load and temperature, and disables RAM, disk, network and process polling. Turn it off to restore your previous metric selection.
- **Control Center button** in the full widget header; the compact strip stays unchanged.
- **Fully custom Control Center window** with its own draggable title bar, minimize, maximize and close controls instead of the standard Windows chrome.
- **One native control center**: live overview, charts/history, processes, gaming sessions and reports, GPU/hardware fans with automatic fail-safe fan control, HID batteries, web panel/profiles and settings.
- **10 interface languages**, 6 vertical and 6 horizontal themes, themes adapting to window size, multi-device HID battery indicators, GPU hotspot telemetry when the driver exposes it.
- **Privacy by default**: history, ping, notifications, web server and game profiles are opt-in/local; no ads or telemetry.

## Requirements and quick start

- Windows 10/11 x64. Download `PulseEye-Setup-<version>.exe` or `PulseEye-<version>-win-x64.zip` from [Releases](https://github.com/Volmemarus362/PulseEye/releases) and verify SHA-256 against `SHA256SUMS.txt`.
- Portable ZIP: extract the whole archive, run `PulseEye.exe`. Windows SmartScreen may warn because the project has no Authenticode certificate; verify the checksum and source before allowing it.
- For CPU/motherboard/SSD temperatures and FPS install/start the sensor helper when prompted. Admin access is not required for basic CPU load, RAM, GPU load and generic disk activity.

## Build from source

```powershell
git clone https://github.com/Volmemarus362/PulseEye.git
cd PulseEye
dotnet build .\PulseEye.csproj -c Release
dotnet run --project .\PulseEye.csproj -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-release.ps1
```

The packaging script publishes a self-contained `win-x64` build to `publish\`, creates archives and checksums in `dist\`, and builds the Inno Setup installer when ISCC is available. `publish\`, `dist\`, `bin\`, `obj\` and `.uitest\` are not committed.

## Safety, updates and privacy

- Optional update check reads public GitHub Releases; updates install only when a release installer and matching SHA-256 are available, and may still show SmartScreen for unsigned binaries. PulseEye does not bypass Windows security warnings.
- Fan control uses NVIDIA NVML or supported LibreHardwareMonitor controls; firmware auto mode resumes on exit, lost control, or critical temperature. Motherboard/CPU control depends on the detected controller and may be unavailable.
- See [SECURITY.md](SECURITY.md), [PRIVACY.md](PRIVACY.md) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Third-party components include .NET, LibreHardwareMonitor, PresentMon and PawnIO under their respective licenses.

## Contributors

- [Volmemarus362](https://github.com/Volmemarus362) — author and maintainer.
- [Vorand3Dart](https://github.com/Vorand3Dart) — the 3.0.0 update.

[License: MIT](LICENSE) · [Changelog](CHANGELOG.md) · [Release notes](RELEASE_NOTES.md)
