# VicePort

![VicePort — white VP logo on a blue-to-pink background with palm silhouettes](docs/assets/viceport-banner.jpg)

[Français](README.fr.md)

VicePort is an independent Windows launcher and manager for GTA VI community ports. Browse active projects, compare documented in-game benchmarks, and manage installed versions from one place.

[**Download for Windows x64**](https://github.com/delysidemanYT1/viceport/releases/latest) · [Report an issue](https://github.com/delysidemanYT1/viceport/issues/new/choose) · [Contribute (French)](CONTRIBUTING.md)

## Install

1. Download and run **VicePort-…-Setup-x64.exe** from **Releases**.
2. After installation, launch **VicePort** from the Windows Start menu. Windows lists it under **Installed apps**.
3. Select **Importer le build** and choose your own compatible Xbox game folder. **Installer le build** appears when a download source is configured.

VicePort installs for the current Windows user, with an optional desktop shortcut. The portable ZIP is also available. Both packages target Windows 10 and 11 x64 with the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section) and include the .NET runtime used by the local service. Releases include SHA-256 checksums. The executables are unsigned.

## Use

To update VicePort itself, open **Réglages → Mise à jour de VicePort** and download the latest official Windows package. Select **Installer et redémarrer** when ready. The update verifies the GitHub SHA-256 digest and keeps your local library, save profiles, and settings. This feature is available starting with 0.6.7.

Select **Series S** or **Series X** under **Profil Xbox** on a compatible installed port. The choice applies when the port next starts. Output resolution has its own setting.

Open an installed port’s **Graphismes** section to set upscaling, DLAA and frame generation for the next launch. Controls depend on the active port version, the detected GPU and installed components. On compatible versions, Foxhound and VIctory-NVIDIA expose DLSS, and Vilocity exposes DLSS or AMD FidelityFX. Choose an existing SDK folder if VicePort cannot find it.

- **Catalogue** shows documented development milestones, rendering issues, and in-game FPS. Filter by NVIDIA, AMD, or Intel. Missing measurements are marked **Non connu** (unknown). **PC de référence** ranks recorded tests for an RTX 5070 Ti, Ryzen 7 7800X3D, and 32 GB of RAM, using results associated with the relevant port versions.
- **Installer** downloads a verified package or builds a pinned source revision. The port page explains any manual installation steps. Building a port from source requires Git, Rust, and the Visual Studio C++ build tools.
- **Installations** lets you launch ports, pin versions, and roll back. Turn on **Mises à jour automatiques** for an installed port to download compatible updates in the background. Versions are kept side by side.
- **Sauvegardes** syncs game progress across compatible profiles before the next launch. Close the running game before switching ports. Each profile keeps its own settings and cache, and overwritten save files are backed up. XCL uses separate save storage.
- **Réglages** provides access to logs, benchmark imports, and transfer settings. VicePort checks the public catalogue and supported GitHub releases at startup and every 15 minutes while it runs. The last known catalogue stays available offline. The community tracker supplies project reports. Ports without a supported package or build recipe are displayed with the installation information available.

The application code and catalogue are MIT-licensed. Game executables, archives, torrents, game data, and saves are excluded from distribution. Ports and dependencies retain their own licenses. VicePort is an independent community project and has no affiliation with Rockstar Games or Take-Two Interactive.

## Build from source

On Windows x64, install PowerShell 7, the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), [Rust with the MSVC toolchain](https://rustup.rs/), and the [Tauri Windows prerequisites](https://v2.tauri.app/start/prerequisites/#windows). The Visual Studio C++ tools must include MSVC and the Windows SDK.

```powershell
pwsh -File scripts/Build-Windows.ps1
pwsh -File scripts/Test-Windows.ps1 -PackageDirectory artifacts/VicePort-0.6.8-Windows-x64
pwsh -File scripts/Build-Installer.ps1 -PackageDirectory artifacts/VicePort-0.6.8-Windows-x64
```

The build scripts write the ZIP, installer, and checksums to `artifacts/`. Building the installer requires [Inno Setup 6](https://jrsoftware.org/isinfo.php). The smoke test checks that the packaged service responds and that a demo transfer can pause, resume, and finish in an isolated profile. [Windows build and test results](https://github.com/delysidemanYT1/viceport/actions/workflows/windows.yml)

| Directory | Contents |
| --- | --- |
| `desktop/src-tauri` | Native window and local service bridge |
| `desktop/ui` | HTML, CSS, and JavaScript interface |
| `desktop/Service` | .NET service, catalogue tracking, and save sync |
| `src/PortCatalog` | JSON catalogue, port adapters, transfers, SQLite storage, and the earlier WPF interface |

## Local data

The app stores its SQLite database, managed installations, profiles, logs, and temporary files under `%LOCALAPPDATA%\VicePort`. Upgrading from Catalogue VI keeps using the existing `%LOCALAPPDATA%\CatalogueGtaVI` directory so that installed versions, saves, and partial transfers remain accessible. The app fetches public information from the port repositories and the community tracker. Your game files and saves stay on your PC. [GTA VI PC Race tracker](https://vuyp.github.io/gta6-pc-race/)

For downloads from an Xbox source you are authorized to use, see the [local configuration guide (French)](docs/configuration-locale.md). To contribute benchmarks or suggest a port, see the [contribution guide (French)](CONTRIBUTING.md).
