# NvForge

Windows desktop tool for checking NVIDIA GPU info, cleaning up drivers, building stripped driver installers, editing NVAPI profiles, and testing tweaks with PresentMon.

I built this so I didn't have to keep juggling DDU, NVCleanstall, NVIDIA Profile Inspector, and random registry scripts after every driver update. It starts without admin rights and with **Dry-Run** turned on by default, so you can see what a button will touch before switching to Live Mode. When it edits anything, it only targets NVIDIA entries, backs things up locally first, and writes every step to the log tab.

## Screenshots

### Diagnostics Dashboard
![NvForge Dashboard](docs/screenshots/dashboard.png)

### Driver Studio
![NvForge Driver Studio](docs/screenshots/driver_studio.png)

### NVIDIA Driver Finder
![NvForge Official Driver Finder](docs/screenshots/driver_finder.png)

### Safe Tweaks & NVAPI DRS
![NvForge Safe Tweaks](docs/screenshots/safe_tweaks.png)

### Per-Game NVAPI Profiles
![NvForge Per-Game NVAPI Profiles](docs/screenshots/game_profiles.png)

### Experimental Lab (NVML Monitor)
![NvForge Experimental Lab](docs/screenshots/experimental_lab.png)

### PresentMon A/B Tweak Verifier
![NvForge PresentMon A/B Tweak Verifier](docs/screenshots/ab_tweak_verifier.png)

### Power & Fan Control
![NvForge Safe Power & Fan Control](docs/screenshots/power_fan_control.png)

## What It Does

### Diagnostics
Reads primary and secondary GPU details via WMI, DXGI (accurate VRAM above 4 GB), and registry metadata. Identifies architectures from Kepler through Blackwell and converts Windows WDDM driver strings into standard NVIDIA versions (`566.36`, `582.66`). Also shows Windows build, HAGS (`HwSchMode`), and Resizable BAR allocations, points you to the right driver branch (`590+`, `582.xx` security branch, or `470.xx` archive), and exports a plain Markdown report for bug reports. No background network calls on startup.

### Driver Studio
- **Driver Finder & Downloader** queries `nvidia.com` only when you click Check, downloads directly into a `.part` file with cancel support, verifies Authenticode signatures, and passes the installer straight into the stripper.
- **NvPurge** uninstalls NVIDIA driver packages, services, scheduled tasks, folders, and registry keys. It combines WMI `Win32_PnPSignedDriver` and `pnputil /enum-drivers` so orphaned `oem*.inf` DriverStore packages still show up (and still works in Safe Mode when WMI is stopped). Before touching anything, it checks Safe Mode and BitLocker status for BCD changes, creates a System Restore Point and JSON snapshot, and pauses/restores Windows Update driver installs (`SearchOrderConfig`).
- **Clean Driver Installer** unpacks an official NVIDIA `.exe` with `7z.exe` / `7za.exe` (or downloads a SHA-256 verified portable 7-Zip copy), keeps `Display.Driver`, `NVI2`, and whichever optional modules you pick, strips telemetry/extra packages, and rewrites `setup.cfg` cleanly.
- **Cache Cleaner** scans and clears `%LOCALAPPDATA%\NVIDIA\DXCache`, `GLCache`, `NV_Cache`, optional `D3DSCache`, and `C:\NVIDIA` while skipping locked files.

### Safe Tweaks & Per-Game NVAPI Profiles
Handles reversible Windows tweaks - PCIe MSI Mode (NVIDIA `PCI\VEN_10DE` display adapters only), DWM Multi-Plane Overlay (`OverlayTestMode`), HAGS (`HwSchMode`), and NVIDIA telemetry opt-out (`OptInOrOutPreference`, `NvTmRep*`/`NvTmMon*` tasks, `NvTelemetryContainer`).

The driver profile tabs talk directly to `nvapi64.dll` via `nvapi_QueryInterface`. You can edit global Low Latency Mode, Frame Rate Limiter V3 (`Off` or `30-500` FPS), Power Management Mode, and Shader Cache Size. Per-game profiles scan installed Steam/Epic/custom games, edit per-exe overrides, and import/export `.nip` XML files compatible with NVIDIA Profile Inspector.

Before the first live change, NvForge saves `tweaks_baseline.json` and backs up `nvdrsdb0.bin` / `nvdrsdb1.bin` so you can roll back cleanly (leaving current MSI Mode alone if a backup is missing or damaged). Settings can also be exported/imported as `.json`.

### Experimental Lab
Hidden by default; turn it on under **About -> Experimental Lab** (`%LOCALAPPDATA%\NvForge\settings.json`).
- **GPU Health** polls `nvml.dll` once a second only while the tab is open. Shows clocks, load/power bars, 60-second sparklines, throttle flags, and PCIe link state (separating normal idle ASPM gen drops from real lane-width bottlenecks).
- **PresentMon A/B Verifier** compares two PresentMon v1/v2 CSV files offline without admin rights, or runs a live Intel PresentMon CLI capture (requires Admin). Computes `1000/Mean(ms)` Avg FPS, `P99`/`P99.9` lows, and stutter counts with a +/-3% noise band, overlays frame-time graphs, and copies a Markdown summary.
- **Power & Fan Control** adjusts NVML power limit within VBIOS bounds and runs a software fan curve with hysteresis and enforced minimums (`>= 40%` at `65 C`, `>= 65%` at `75 C`, `100%` emergency override at `min(83 C, shutdown - 10 C)`). If telemetry fails 3 times in a row or the app exits/suspends, fans drop back to hardware Auto. Optionally registers `\NvForge\StartupTuning` to re-apply settings at logon; before applying, it checks for leftover crash locks, recent Windows Event Log BSOD/dirty-shutdown/TDR entries, and GPU PCI ID changes, and holding `Left Ctrl` or `Left Shift` at logon skips it once.

## Notes & Limitations

- Diagnostics, offline PresentMon CSV analysis, NVML monitoring, and Dry-Run previews work without Administrator rights. Live registry/service/driver edits, NvPurge, PresentMon ETW capture, and NVML power/fan writes need elevation.
- NVML power limit and manual fan speed depend on GPU and driver support (some laptops report `NotSupported`). No voltage or clock overclocking.
- Toggling BCD Safe Boot on a BitLocker-encrypted drive can ask for your 48-digit recovery key on reboot, and Windows Hello PIN may not work in Safe Mode. Keep your recovery key and account password handy first.
- Release builds from GitHub Actions aren't code-signed yet, so Windows SmartScreen may pop up on first launch.

## Windows SmartScreen

Official binaries are built from this repo by [`.github/workflows/release.yml`](.github/workflows/release.yml).

### Release v0.6.0 Verification

- **File:** `NvForge.exe` (`74,859,825` bytes)
- **SHA-256:** `5340b6d1b5eb4558b1c4b4b0c5e683bcc75e6b86a09f715097d206388b5baf55`
- **VirusTotal:** [1/69 detections](https://www.virustotal.com/gui/file/5340b6d1b5eb4558b1c4b4b0c5e683bcc75e6b86a09f715097d206388b5baf55) - single heuristic false positive from `Bkav Pro` (`W32.Malware.CF4C1D74`) on the unsigned `.NET 8` single-file binary; 68/69 engines report clean (including Microsoft Defender, BitDefender, Kaspersky, ESET-NOD32, CrowdStrike Falcon, and Malwarebytes).

![VirusTotal Report v0.6.0](docs/screenshots/virustotal_v0.6.0.png)

Every release on the [Releases page](https://github.com/Artem-462/NvForge/releases) also includes `SHA256SUMS.txt`. Check locally with PowerShell:

```powershell
Get-FileHash .\NvForge.exe -Algorithm SHA256
```

## Building from Source

Requires Windows 10/11 (x64) and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet restore NvForge.sln
dotnet build NvForge.sln -c Release
dotnet test NvForge.sln -c Release
dotnet run --project src/NvForge.UI/NvForge.UI.csproj

# Single-file win-x64 build
dotnet publish src/NvForge.UI/NvForge.UI.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

## Project Layout

```text
NvForge.sln
├── .github/workflows/release.yml
├── src/
│   ├── NvForge.Core/    # Diagnostics, driver catalog, NvPurge, stripper, tweaks, NVAPI/NVML, PresentMon A/B
│   ├── NvForge.UI/      # WPF-UI desktop app (asInvoker) and Locales/*.json (EN/RU/UK)
│   └── NvForge.Tests/   # xUnit tests (mocked and temp-sandboxed, no host edits)
├── LICENSE
└── README.md
```

## Planned

- Guided V/F curve undervolt watchdog with stability fallback
- Code-signed release builds

## License

[MIT License](LICENSE).
