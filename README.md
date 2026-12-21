# WinQEMU

WinQEMU (`winqemufrontend`) is a Windows-native consumer and power-user virtual machine manager for stock QEMU. Create, install, run, pause, reset, snapshot, clone, export and inspect virtual machines across `x86_64`, `i386`, `aarch64`, `riscv64` and `ppc64` without a terminal or QEMU command-line flags. It is built with C#, .NET 10, Windows App SDK and WinUI 3.

| Home Library, dark | Home Library, light |
|---|---|
| ![Home Library Dark](docs/qa-screenshots/01-library-dark-wide.png) | ![Home Library Light](docs/qa-screenshots/02-library-light-wide.png) |

| Express "New VM" wizard | Advanced hardware editor |
|---|---|
| ![Express New VM Wizard](docs/qa-screenshots/04-express-new-vm-wizard.png) | ![Advanced Hardware Editor](docs/qa-screenshots/05-advanced-hardware-editor.png) |

## Features

- Windows 11 Fluent Design (WinUI 3): Mica/Acrylic backdrop, dark and light themes, responsive wide and snapped layouts, full keyboard navigation and UI Automation metadata
- WHPX hardware acceleration with automatic TCG fallback for cross-architecture guests, and honest per-VM accelerator badges
- Express "New VM from ISO" wizard that auto-classifies Windows, Linux, BSD and macOS ISOs and generates Cloud-Init or `Autounattend.xml` seed ISOs in pure C#
- Embedded guest display: a pure-C# RFB 3.8 VNC client with clipboard sync, screenshot capture and detachable console windows
- Event-driven QMP control plane with live `STOP`/`RESUME`/`RESET`/`POWERDOWN`/`SHUTDOWN` events, a protocol inspector and a serial console
- QCOW2 snapshots (offline and live), full and linked clones, and Zip-Slip-hardened `.qvm` portable packages

## Requirements

- Windows 11
- .NET 10 SDK (pinned to 10.0.405 in `global.json`)
- QEMU (`qemu-system-x86_64.exe` and `qemu-img.exe`) in a discoverable directory; WHPX for hardware acceleration

## Build

```powershell
dotnet build WinQemu.sln
dotnet test WinQemu.sln
```

## Run

```powershell
dotnet run --project src/App/WinQemu.App.csproj
```

Publish a standalone self-contained build:

```powershell
dotnet publish src/App/WinQemu.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -p:DebugType=embedded -o artifacts/win-x64
```

## Usage

Point WinQEMU at your QEMU install in Settings (or use the in-app Install QEMU button), then create a VM from an installer ISO with the Express wizard or configure hardware manually. Snapshots, clones and exports are managed per VM from the library.

## License

MIT. See [LICENSE](LICENSE).
