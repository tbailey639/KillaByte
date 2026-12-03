<p align="center">
  <img src="assets/killabyte-logo.png" alt="KillaByte Logo" width="220" />
</p>

# KillaByte

KillaByte shrinks installed PC games on Windows 10 and Windows 11 using built-in NTFS compression (`wof.sys`) so games stay playable without decompressing anything manually.

Made by **Mad Scientist** ([tbailey639](https://github.com/tbailey639)).

## What it does

- Uses the Win32 Windows Overlay Filter API (`DeviceIoControl`) directly in-process instead of spawning `compact.exe` for every file. Supports `XPRESS4K`, `XPRESS8K`, `XPRESS16K`, and `LZX`.
- `Auto` mode picks `XPRESS4K` for executables, DLLs, shaders, configs, and files under 2 MB, `XPRESS8K` for medium files, and `LZX` for non-system language packs or large files where `LZX` gains at least 5% more than `XPRESS`.
- Pre-screens large files across multiple offsets for high Shannon entropy, packed signatures (Zstd, LZ4, Bink, Vorbis/Opus), cluster boundaries, and a configurable minimum savings cutoff (default 8% on SSD, 5% on HDD) to avoid wasted SSD writes.
- Auto-detects SSD vs. HDD drives, uses 1 sequential worker on HDD or up to 2 workers on SSDs when CPU budget permits, and upgrades legacy NTFS LZNT1 files to WOF.
- Keeps background compression quiet with background CPU/I/O priority, Windows EcoQoS, a CPU watchdog, disk I/O throttling (`MB/s`), and auto-pause triggers for games, fullscreen apps, battery power, CPU temperatures, and Windows Update.
- Scans Steam, Epic, GOG, Ubisoft, EA, Battle.net, Xbox/Game Pass (`Unsupported` protected folders), and custom folders, excluding DirectStorage titles by default and relaxing anti-cheat warnings per game once cleanly benchmarked.
- Includes search, status filters, sorting, per-extension file inspection, WOF coverage audits, offline patch/verify manifest checks, cold-launch and read benchmarks, crash-safe resume journals, per-game logs, GitHub update checks, and tray minimization.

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

Publish a standalone v1.1 single-file executable:

```powershell
dotnet publish KillaByte.App/KillaByte.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o dist/KillaByte-v1.1-win-x64
```

## Verification

- Unit and NTFS WOF integration tests: [`KillaByte.Tests/`](KillaByte.Tests/KillaByteTests.cs)
- Ground-up test and real-game verification report (`Don't Fret Demo`): [`TEST/KillaByte_Verification_Report.md`](TEST/KillaByte_Verification_Report.md)
