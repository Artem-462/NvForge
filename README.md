# NvForge

NvForge is an open-source Windows desktop utility for inspecting, maintaining, and tuning NVIDIA GPUs and drivers.

The app starts unprivileged (`asInvoker`) with **Dry-Run Mode** enabled by default so every write action can be previewed first. When switched to Live Mode, changes are restricted to NVIDIA-only allowlists, preceded by local JSON or DRS binary backups, and recorded in the in-app activity log.

## Screenshots

### System & GPU Diagnostics
![NvForge Dashboard](docs/screenshots/dashboard.png)

### Driver Studio
![NvForge Driver Studio](docs/screenshots/driver_studio.png)

### Official NVIDIA Driver Finder
![NvForge Official Driver Finder](docs/screenshots/driver_finder.png)

### Safe Tweaks & NVAPI DRS
![NvForge Safe Tweaks](docs/screenshots/safe_tweaks.png)

### Per-Game NVAPI Profiles
![NvForge Per-Game NVAPI Profiles](docs/screenshots/game_profiles.png)

### Experimental Lab (Opt-In NVML Monitor)
![NvForge Experimental Lab](docs/screenshots/experimental_lab.png)

### PresentMon A/B Tweak Verifier
![NvForge PresentMon A/B Tweak Verifier](docs/screenshots/ab_tweak_verifier.png)

### Safe Power & Fan Control
![NvForge Safe Power & Fan Control](docs/screenshots/power_fan_control.png)

## Features

- **Diagnostics (Read-Only)**
  - Reads primary and secondary adapter details from WMI, DXGI (accurate VRAM above 4 GB), and registry metadata.
  - Identifies NVIDIA microarchitecture (`Kepler` through `Blackwell`) and converts WMI driver versions into standard NVIDIA numbers (`566.36`, `582.66`).
  - Reports Windows edition/build, HAGS (`HwSchMode`), and Resizable BAR PCI memory allocations.
  - Suggests an appropriate driver branch (`590+`, `582.xx` security branch, or `470.xx` archive) and exports a Markdown diagnostic summary.
  - Includes a live activity log viewer and a manual-only GitHub Releases update check (no background network calls on startup).

- **Driver Studio**
  - **Official NVIDIA Driver Finder & Downloader:** Manual lookup against official NVIDIA catalog endpoints using an HTTPS host allowlist, streaming `.part` downloads with cancellation, Authenticode signature verification, and handoff into the Clean Driver Installer.
  - **NvPurge:** NVIDIA-only driver uninstaller combining WMI `Win32_PnPSignedDriver` and `pnputil /enum-drivers` (to catch orphaned `oem*.inf` DriverStore packages and work in Safe Mode if WMI is stopped). Uses allowlists for packages, services, scheduled tasks, folders, and registry roots; checks Safe Mode and BitLocker status before changing BCD; creates a System Restore Point and JSON snapshot; and pauses/restores Windows Update automatic driver installation (`SearchOrderConfig`).
  - **Clean Driver Installer:** Extracts an official NVIDIA `.exe` via `7z.exe` / `7za.exe` (with optional SHA-256 verified portable 7-Zip download), retains `Display.Driver`, `NVI2`, and chosen optional modules, removes telemetry/extra packages, and sanitizes `setup.cfg`.
  - **Shader & Cache Cleaner:** Scans and cleans `%LOCALAPPDATA%\NVIDIA\DXCache`, `GLCache`, `NV_Cache`, optional `D3DSCache`, and `C:\NVIDIA` while skipping locked files.

- **Safe Tweaks & NVAPI DRS**
  - **Windows & Interrupt Settings:** NVIDIA-only PCIe MSI Mode (`PCI\VEN_10DE` display allowlist), DWM Multi-Plane Overlay (`OverlayTestMode`), HAGS (`HwSchMode`), and NVIDIA telemetry opt-out (`OptInOrOutPreference`, `NvTmRep*`/`NvTmMon*` tasks, `NvTelemetryContainer`).
  - **Global NVAPI Profile (`nvapi64.dll`):** Native `nvapi_QueryInterface` wrapper for Low Latency Mode (`Off`/`On`/`Ultra`), Frame Rate Limiter V3 (`Off` or `30-500` FPS), Power Management Mode, and Shader Cache Size.
  - **Per-Game NVAPI Profiles & `.nip` Import/Export:** Discovers installed Steam/Epic/custom games, edits per-executable DRS overrides, and imports/exports validated NVIDIA Profile Inspector `.nip` XML files.
  - **Backups & Rollback:** Writes an immutable `tweaks_baseline.json` on first live apply, backs up `nvdrsdb0.bin` / `nvdrsdb1.bin`, restores from baseline (preserving current MSI Mode if a baseline file is missing or corrupted), and supports `.json` profile import/export.

- **Experimental Lab (Opt-In)**
  - Hidden by default; enable from **About -> Experimental Lab** (`%LOCALAPPDATA%\NvForge\settings.json`).
  - **GPU Health (Read-Only):** Polls `nvml.dll` at `1000 ms` only while the tab is visible, displaying load/memory/power bars, 60-second temperature and power sparklines, PCIe link health (separating idle ASPM gen drops from lane-width reductions), and 64-bit throttle reason flags.
  - **PresentMon A/B Tweak Verifier (Read-Only CSV / Live ETW Capture):** Imports Intel PresentMon v1/v2 CSVs offline without elevation, or runs an optional Intel-signed PresentMon CLI capture (requires Administrator). Isolates the target or dominant non-system process, computes `1000/Mean(ms)` Avg FPS, `P99` / `P99.9` lows, and stutter count with a +/-3% noise threshold, plots overlaid frame times, and copies a Markdown report.
  - **Power & Fan Control (Live Hardware Control):** Session-only NVML power limit clamped to VBIOS bounds and a software fan curve with enforced thermal floors (`>= 40%` at `65 C`, `>= 65%` at `75 C`, emergency `100%` override at `min(83 C, shutdown - 10 C)`), configurable hysteresis, a 3-failure watchdog, automatic hardware Auto restoration on stop, suspend, or exit, and optional Windows Startup Auto-Apply (`\NvForge\StartupTuning`) with 4-layer BSOD/crash/TDR auto-reset and `Left Ctrl`/`Left Shift` logon bypass.

## Known Limitations

- **Elevation requirements:** Diagnostics, offline PresentMon CSV analysis, NVML monitoring, and Dry-Run previews work without Administrator rights. Live registry/service/driver writes, NvPurge, PresentMon ETW capture, and NVML power/fan writes require running NvForge as Administrator.
- **Hardware & driver support:** NVML power limit and manual fan control depend on GPU/driver support (some laptop GPUs and drivers report `NotSupported`). By default tuning settings apply only to the current session unless opt-in Windows Startup Auto-Apply is enabled; voltage and clock overclocking are not implemented.
- **Safe Mode & BitLocker:** Changing BCD Safe Boot on systems with BitLocker or Device Encryption can prompt for a 48-digit BitLocker recovery key, and Windows Hello PIN may not work in Safe Mode. Have your recovery key and account password ready before enabling Safe Boot.
- **Unsigned binaries:** GitHub Actions release executables are currently unsigned, so Windows Defender SmartScreen may warn on first launch.

## Windows SmartScreen & Verification

All official binaries are built from this repository by [`.github/workflows/release.yml`](.github/workflows/release.yml). You can inspect the code or build locally from source below.

### Release v0.6.0 Verification

- **File:** `NvForge.exe` (`74,859,825` bytes)
- **SHA-256:** `5340b6d1b5eb4558b1c4b4b0c5e683bcc75e6b86a09f715097d206388b5baf55`
- **VirusTotal:** [1/69 detections](https://www.virustotal.com/gui/file/5340b6d1b5eb4558b1c4b4b0c5e683bcc75e6b86a09f715097d206388b5baf55) - single heuristic false positive from `Bkav Pro` (`W32.Malware.CF4C1D74`) on the unsigned `.NET 8` single-file binary; 68/69 engines report clean (including Microsoft Defender, BitDefender, Kaspersky, ESET-NOD32, CrowdStrike Falcon, and Malwarebytes).

![VirusTotal Report v0.6.0](docs/screenshots/virustotal_v0.6.0.png)

Each GitHub Release on the [Releases page](https://github.com/Artem-462/NvForge/releases) includes a `SHA256SUMS.txt` file. Verify a downloaded binary locally with PowerShell:

```powershell
Get-FileHash .\NvForge.exe -Algorithm SHA256
```

## Building from Source

### Prerequisites

- Windows 10 or Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Commands

```powershell
# Restore NuGet packages
dotnet restore NvForge.sln

# Build Release
dotnet build NvForge.sln -c Release

# Run unit tests (offline/mocked, temp-sandboxed, no host mutations)
dotnet test NvForge.sln -c Release

# Run the desktop application
dotnet run --project src/NvForge.UI/NvForge.UI.csproj

# Publish self-contained single-file binary (win-x64)
dotnet publish src/NvForge.UI/NvForge.UI.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

## Repository Layout

```text
NvForge.sln
├── .github/workflows/release.yml   # CI build, test, and win-x64 release publish
├── src/
│   ├── NvForge.Core/               # Hardware probes, driver finder/downloader, NvPurge, stripper, cache cleaner, tweaks, NVAPI/NVML, PresentMon A/B
│   ├── NvForge.UI/                 # WPF-UI desktop client (asInvoker) and Locales/*.json (EN/RU/UK)
│   └── NvForge.Tests/              # xUnit safety, allowlist, rollback, driver catalog, NVML, PresentMon, and localization tests
├── LICENSE
└── README.md
```

## Roadmap

- Guided V/F curve undervolt watchdog with automatic stability fallback
- Code-signed release binaries

## License

Licensed under the [MIT License](LICENSE).
