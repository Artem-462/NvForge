# NvForge

Open-source Windows desktop utility for NVIDIA GPU diagnostics, driver cleanup, driver installer stripping, shader cache maintenance, reversible system/driver tweaks, and read-only NVML telemetry.

Runs unprivileged (`asInvoker`) with **Dry-Run Mode** enabled by default on startup. Live mutations enforce strict NVIDIA-only allowlists, save local JSON backups before modifying settings, and log every action in-app.

## Screenshots

### System & GPU Diagnostics
![NvForge Dashboard](docs/screenshots/dashboard.png)

### Driver Studio
![NvForge Driver Studio](docs/screenshots/driver_studio.png)

### Safe Tweaks & NVAPI DRS
![NvForge Safe Tweaks](docs/screenshots/safe_tweaks.png)

### Experimental Lab (Opt-In NVML Monitor)
![NvForge Experimental Lab](docs/screenshots/experimental_lab.png)

## Features

- **Diagnostics**
  - Detects primary and secondary GPUs via WMI, DXGI (`>4 GB` VRAM accuracy), and read-only registry metadata.
  - Classifies NVIDIA microarchitecture (`Kepler` through `Blackwell`) and formats WMI driver strings into standard NVIDIA versions (`566.36`, `582.66`).
  - Checks Windows edition/build, HAGS (`HwSchMode`), and Resizable BAR PCI memory allocations.
  - Advises an appropriate driver branch (`590+`, `582.xx` security branch, or `470.xx` EOL) and copies a Markdown diagnostic summary for GitHub issues.
  - Live activity log viewer with plain-text clipboard export.

- **Driver Studio**
  - **NvPurge:** Open-source NVIDIA driver uninstaller using language-independent WMI `Win32_PnPSignedDriver` queries and strict allowlists for packages, services, scheduled tasks, folders, and registry roots. Enforces a Safe Mode guard (with `msconfig` / `bcdedit` helpers), creates a System Restore Point, saves a JSON snapshot, and pauses/restores Windows Update automatic driver installation (`SearchOrderConfig`).
  - **Clean Driver Installer:** Extracts an official NVIDIA `.exe` installer via `7z.exe` / `7za.exe`, keeps `Display.Driver` + `NVI2` and chosen optional components, strips telemetry/bloat, and sanitizes `setup.cfg`.
  - **Shader & Cache Cleaner:** Scans and cleans `%LOCALAPPDATA%\NVIDIA\DXCache`, `GLCache`, `NV_Cache`, optional `D3DSCache`, and `C:\NVIDIA` while skipping locked files.

- **Safe Tweaks & Native NVAPI DRS**
  - **Windows & Interrupts:** NVIDIA-only PCIe MSI Mode (`PCI\VEN_10DE` display allowlist), DWM Multi-Plane Overlay (`OverlayTestMode`), HAGS (`HwSchMode`), and NVIDIA telemetry opt-out (`OptInOrOutPreference`, `NvTmRep*`/`NvTmMon*` tasks, `NvTelemetryContainer`).
  - **NVAPI Global Driver Profile (`nvapi64.dll`):** Native `nvapi_QueryInterface` wrapper for Low Latency Mode (`Off`/`On`/`Ultra`), Frame Rate Limiter V3 (`Off` or `30-500` FPS), Power Management Mode, and Shader Cache Size.
  - **Backup & Profiles:** Creates an immutable `tweaks_baseline.json` on first live apply, backs up `nvdrsdb0.bin` / `nvdrsdb1.bin`, supports one-click baseline rollback, includes 3 presets, and imports/exports validated `.json` tweak profiles.

- **Experimental Lab (Opt-In)**
  - Disabled by default; enabled from **About -> Experimental Lab** (`%LOCALAPPDATA%\NvForge\settings.json`).
  - Strictly read-only `nvml.dll` monitor polling at `1000 ms` only while the view is active: GPU load/memory/power bars, 60-second temperature and power sparklines, PCIe link health check (distinguishing ASPM idle drops from lane-width bottlenecks), and 64-bit throttle reason decoding.

## Windows SmartScreen

Release binaries built by GitHub Actions are currently unsigned. Windows Defender SmartScreen may display a *"Windows protected your PC"* prompt on first launch.

All official binaries are built directly from this repository by [`.github/workflows/release.yml`](.github/workflows/release.yml). You can audit the source or build locally from source below.

### Release v0.3.0 Verification

- **File:** `NvForge.exe` (`74,540,384` bytes)
- **SHA-256:** `9c5b5cbc374ff74a0fd9cec155a6030e1230037922c53457f61a72e2960210f7`
- **VirusTotal:** [0/69 detections](https://www.virustotal.com/gui/file/9c5b5cbc374ff74a0fd9cec155a6030e1230037922c53457f61a72e2960210f7)

![VirusTotal Report v0.3.0](docs/screenshots/virustotal_v0.3.0.png)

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
│   ├── NvForge.Core/               # Hardware probes, NvPurge, stripper, cache cleaner, tweaks, NVAPI/NVML
│   ├── NvForge.UI/                 # WPF-UI desktop client (asInvoker) and Locales/*.json (EN/RU/UK)
│   └── NvForge.Tests/              # xUnit safety, allowlist, rollback, NVML, and localization tests
├── LICENSE
└── README.md
```

## Roadmap

- PresentMon ETW A/B frame-time and latency comparison for tweak verification
- Guided V/F curve undervolt watchdog with automatic stability fallback
- Code-signed release binaries

## License

Licensed under the [MIT License](LICENSE).
