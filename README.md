# NvForge

Open-source Windows desktop utility for NVIDIA GPU diagnostics, official driver lookup/download, driver cleanup and installer stripping, shader cache maintenance, reversible system/driver tweaks, read-only NVML telemetry, and PresentMon A/B tweak verification.

Runs unprivileged (`asInvoker`) with **Dry-Run Mode** enabled by default on startup. Live mutations enforce strict NVIDIA-only allowlists, save local JSON backups before modifying settings, and log every action in-app.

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

- **Diagnostics**
  - Detects primary and secondary GPUs via WMI, DXGI (`>4 GB` VRAM accuracy), and read-only registry metadata.
  - Classifies NVIDIA microarchitecture (`Kepler` through `Blackwell`) and formats WMI driver strings into standard NVIDIA versions (`566.36`, `582.66`).
  - Checks Windows edition/build, HAGS (`HwSchMode`), and Resizable BAR PCI memory allocations.
  - Advises an appropriate driver branch (`590+`, `582.xx` security branch, or `470.xx` EOL) and copies a Markdown diagnostic summary for GitHub issues.
  - Live activity log viewer with plain-text clipboard export.
  - Manual-only GitHub Releases update checker with strict HTTPS allowlisting (zero background network calls).

- **Driver Studio**
  - **Official NVIDIA Driver Finder & Downloader:** Manual-only lookup against official NVIDIA catalog endpoints with a strict HTTPS host allowlist, streaming `.part` download with cancellation support, and automatic handoff to Clean Driver Installer.
  - **NvPurge:** Open-source NVIDIA driver uninstaller using language-independent WMI `Win32_PnPSignedDriver` queries and strict allowlists for packages, services, scheduled tasks, folders, and registry roots. Enforces a Safe Mode guard (with `msconfig` / `bcdedit` helpers), creates a System Restore Point, saves a JSON snapshot, and pauses/restores Windows Update automatic driver installation (`SearchOrderConfig`).
  - **Clean Driver Installer:** Extracts an official NVIDIA `.exe` installer via `7z.exe` / `7za.exe` (with optional SHA-256 verified portable 7-Zip download preview/provisioning), keeps `Display.Driver` + `NVI2` and chosen optional components, strips telemetry/bloat, and sanitizes `setup.cfg`.
  - **Shader & Cache Cleaner:** Scans and cleans `%LOCALAPPDATA%\NVIDIA\DXCache`, `GLCache`, `NV_Cache`, optional `D3DSCache`, and `C:\NVIDIA` while skipping locked files.

- **Safe Tweaks & Native NVAPI DRS**
  - **Windows & Interrupts:** NVIDIA-only PCIe MSI Mode (`PCI\VEN_10DE` display allowlist), DWM Multi-Plane Overlay (`OverlayTestMode`), HAGS (`HwSchMode`), and NVIDIA telemetry opt-out (`OptInOrOutPreference`, `NvTmRep*`/`NvTmMon*` tasks, `NvTelemetryContainer`).
  - **NVAPI Global Driver Profile (`nvapi64.dll`):** Native `nvapi_QueryInterface` wrapper for Low Latency Mode (`Off`/`On`/`Ultra`), Frame Rate Limiter V3 (`Off` or `30-500` FPS), Power Management Mode, and Shader Cache Size.
  - **Per-Game NVAPI Profiles & `.nip` Import/Export:** Discovers installed games, edits per-executable NVAPI DRS settings, and imports/exports validated NVIDIA Profile Inspector `.nip` XML files.
  - **Backup & Profiles:** Creates an immutable `tweaks_baseline.json` on first live apply, backs up `nvdrsdb0.bin` / `nvdrsdb1.bin`, supports one-click baseline rollback, includes 3 presets, and imports/exports validated `.json` tweak profiles.

- **Experimental Lab (Opt-In)**
  - Disabled by default; enabled from **About -> Experimental Lab** (`%LOCALAPPDATA%\NvForge\settings.json`).
  - Strictly read-only `nvml.dll` monitor polling at `1000 ms` only while the view is active: GPU load/memory/power bars, 60-second temperature and power sparklines, PCIe link health check (distinguishing ASPM idle drops from lane-width bottlenecks), and 64-bit throttle reason decoding.
  - **PresentMon A/B Tweak Verifier:** Offline Intel PresentMon v1/v2 CSV import and optional Intel PresentMon CLI capture (with HTTPS-allowlisted download preview/provisioning); computes `1000/Mean(ms)` Avg FPS, `P99` / `P99.9` lows, and stutter count with a +/-3% margin-of-error verdict, overlaid frame-time chart, and Markdown report export.
  - **Power & Fan Control:** Session-only official NVML power limit clamped strictly to VBIOS bounds and software fan curve with unbypassable thermal floors (`>= 40%` at `65 C`, `>= 65%` at `75 C`, emergency `100%` override at `min(83 C, shutdown - 10 C)`), configurable hysteresis, 3-failure fail-safe watchdog, and guaranteed hardware Auto restore on stop or exit.

## Windows SmartScreen

Release binaries built by GitHub Actions are currently unsigned. Windows Defender SmartScreen may display a *"Windows protected your PC"* prompt on first launch.

All official binaries are built directly from this repository by [`.github/workflows/release.yml`](.github/workflows/release.yml). You can audit the source or build locally from source below.

### Release v0.4.0 Verification

- **File:** `NvForge.exe` (`74,634,304` bytes)
- **SHA-256:** `ca003024aa49eef73e764dadd694ef68a26f2e605dc0ffaafbd3cfd03ba6d552`
- **VirusTotal:** [0/69 detections](https://www.virustotal.com/gui/file/ca003024aa49eef73e764dadd694ef68a26f2e605dc0ffaafbd3cfd03ba6d552)

![VirusTotal Report v0.4.0](docs/screenshots/virustotal_v0.4.0.png)

Every GitHub Release on the [Releases page](https://github.com/Artem-462/NvForge/releases) also attaches an auto-generated `SHA256SUMS.txt` checksum file. You can verify a downloaded binary locally with PowerShell:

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

# Run unit tests (mocked/temp-sandboxed, no host mutations)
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
