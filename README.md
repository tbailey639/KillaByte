<p align="center">
  <img src="assets/killabyte-logo.png" alt="KillaByte Logo" width="220" />
</p>

# KillaByte

KillaByte shrinks installed PC games on Windows 10 and Windows 11 using built-in NTFS compression (`wof.sys`) so games stay playable without decompressing anything manually.

Made by **Mad Scientist** ([tbailey639](https://github.com/tbailey639)).

## What it does

- Uses the Win32 Windows Overlay Filter API (`DeviceIoControl`) directly in-process instead of spawning `compact.exe` for every file. Supports `XPRESS4K`, `XPRESS8K`, `XPRESS16K`, and `LZX`.
- `Auto` mode picks `XPRESS4K` for executables, DLLs, shaders, configs, and files under 2 MB, `XPRESS8K` for medium files, and `LZX` for files 50 MB and larger. You can override this globally or per game.
- Keeps background compression quiet by running workers at background CPU/I/O priority with Windows EcoQoS (`1-2` workers), a configurable CPU budget watchdog, disk I/O throttling (`MB/s`), and auto-pause triggers for games, fullscreen apps, battery power, high CPU temps, and Windows Update.
- Scans Steam, Epic, GOG, Ubisoft, EA, Battle.net, Xbox/Game Pass (`Unsupported` protected folders), and custom folders.
- Excludes DirectStorage titles by default and flags untested anti-cheat games until you have compressed and benchmarked them cleanly.
- Estimates space savings before compressing using 64 KB file samples via Windows `cabinet.dll` XPRESS compression and adjusts projections from past runs.
- Includes a before/after read benchmark (plus optional `PresentMon.exe` 1% and 0.1% low FPS parsing), a folder watcher that spots launcher verify resets or patches, crash-safe resume journals, per-game logs, and diagnostics zip export.
- Follows Windows 10/11 system light, dark, and high-contrast themes with system tray minimization and an optional Desktop shortcut.

## Requirements

- Windows 10 (build 10240 or newer) or Windows 11
- NTFS fixed drive (exFAT, FAT32, ReFS, network, and removable drives are skipped)
- [.NET 10 SDK](https://dotnet.microsoft.com/) if building from source

## Build and test

```powershell
# Build Release
dotnet build KillaByte.slnx --configuration Release

# Run the app
dotnet run --project KillaByte.App/KillaByte.App.csproj --configuration Release

# Run tests
dotnet test --configuration Release
```

Publish a standalone v1.0 single-file executable:

```powershell
dotnet publish KillaByte.App/KillaByte.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o dist/KillaByte-v1.0-win-x64
```

## Verification

- Unit and NTFS WOF integration tests: [`KillaByte.Tests/`](KillaByte.Tests/KillaByteTests.cs)
- Ground-up test and real-game verification report (`Don't Fret Demo`): [`TEST/KillaByte_Verification_Report.md`](TEST/KillaByte_Verification_Report.md)
