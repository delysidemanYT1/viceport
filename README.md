# Catalogue VI

[Français](README.fr.md)

Catalogue VI is an independent Windows launcher and manager for GTA VI community ports. Browse active projects, compare documented in-game benchmarks, and manage installed versions from one place.

[**Download for Windows x64**](https://github.com/delysidemanYT1/catalogue-vi/releases/latest) · [Report an issue](https://github.com/delysidemanYT1/catalogue-vi/issues/new/choose) · [Contribute (French)](CONTRIBUTING.md)

## Install

1. Download the latest **Catalogue-VI-…-Windows-x64.zip** from **Releases**.
2. Extract the entire archive and open **Catalogue VI.exe**. Keep **Catalogue.Service.exe** and the `Catalog` directory beside it.
3. Import your own compatible Xbox game folder to use a port. Select **Télécharger la démo** to try a resumable download with sample data.

The portable package targets Windows 10 and 11 x64 with the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section). It includes the .NET runtime used by the local service. Releases include a SHA-256 checksum for the ZIP. The executable is unsigned.

## Use

- **Catalogue** shows documented development milestones, rendering issues, and in-game FPS. Filter by NVIDIA, AMD, or Intel. Missing measurements are marked **Non connu** (unknown). **PC de référence** ranks recorded tests for an RTX 5070 Ti, Ryzen 7 7800X3D, and 32 GB of RAM, using results associated with the relevant port versions.
- **Installer** downloads a verified package or builds a pinned source revision. The port page explains any manual installation steps. Building a port from source requires Git, Rust, and the Visual Studio C++ build tools.
- **Installations** lets you launch ports, pin versions, and roll back. Enable automatic updates per port when a supported package is available.
- **Sauvegardes** syncs game progress across compatible profiles before the next launch. Close the running game before switching ports. Each profile keeps its own settings and cache, and overwritten save files are backed up. XCL uses separate save storage.
- **Réglages** provides access to logs, benchmark imports, and transfer settings. The app refreshes public catalogue data at startup and every 15 minutes while it runs. It labels figures from the community tracker with their source.

The application code and catalogue are MIT-licensed. Game executables, archives, torrents, game data, and saves are excluded from distribution. Ports and dependencies retain their own licenses. Catalogue VI is an independent community project and has no affiliation with Rockstar Games or Take-Two Interactive.

## Build from source

On Windows x64, install PowerShell 7, the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), [Rust with the MSVC toolchain](https://rustup.rs/), and the [Tauri Windows prerequisites](https://v2.tauri.app/start/prerequisites/#windows). The Visual Studio C++ tools must include MSVC and the Windows SDK.

```powershell
pwsh -File scripts/Build-Windows.ps1
pwsh -File scripts/Test-Windows.ps1 -PackageDirectory artifacts/Catalogue-VI-0.6.1-Windows-x64
```

The build script writes the ZIP and its checksum to `artifacts/`. The smoke test checks that the packaged service responds and that a demo transfer can pause, resume, and finish in an isolated profile. [Windows build and test results](https://github.com/delysidemanYT1/catalogue-vi/actions/workflows/windows.yml)

| Directory | Contents |
| --- | --- |
| `desktop/src-tauri` | Native window and local service bridge |
| `desktop/ui` | HTML, CSS, and JavaScript interface |
| `desktop/Service` | .NET service, catalogue tracking, and save sync |
| `src/PortCatalog` | JSON catalogue, port adapters, transfers, SQLite storage, and the earlier WPF interface |

## Local data

The app stores its SQLite database, managed installations, profiles, logs, and temporary files under `%LOCALAPPDATA%\CatalogueGtaVI`. It fetches public information from the port repositories and the community tracker. Your game files and saves stay on your PC. [GTA VI PC Race tracker](https://vuyp.github.io/gta6-pc-race/)

For downloads from an Xbox source you are authorized to use, see the [local configuration guide (French)](docs/configuration-locale.md). To contribute benchmarks or suggest a port, see the [contribution guide (French)](CONTRIBUTING.md).
