# WinQEMU

![Home Library, dark mode](docs/qa-screenshots/01-library-dark-wide.png)

![Home Library, light mode](docs/qa-screenshots/02-library-light-wide.png)

## Build / Run / Install

Requires the .NET 10 SDK (pinned to 10.0.405 in `global.json`) and QEMU (`qemu-system-x86_64.exe` + `qemu-img.exe`) installed in a discoverable directory.

```powershell
# Restore & build the full solution
dotnet build WinQemu.sln

# Run all automated test suites (Unit, FakeQmp, QemuIntegration, UI layout + launch smoke)
dotnet test WinQemu.sln

# Launch the WinUI 3 application
dotnet run --project src/App/WinQemu.App.csproj

# Publish standalone self-contained Release binaries locally (win-x64)
dotnet publish src/App/WinQemu.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -p:DebugType=embedded -o artifacts/win-x64
```

## License

MIT. See [LICENSE](LICENSE).
