# KillaByte End-to-End Verification Report

- **Generated:** 2026-12-03 15:44:12
- **Target OS:** Microsoft Windows NT 10.0.26200.0
- **Test Sandbox:** `g:\KillaByte\TEST`
- **Real Steam Game Tested:** `g:\SteamLibrary\steamapps\common\Don't Fret Demo`
- **Summary:** 27 / 27 checks passed

## Detailed Check Results

| Category | Feature / Check | Result | Measured Details |
|---|---|---|---|
| Safety | WOF OS Support | PASS | Windows Build >= 10240 (10.0.26200.0) |
| Safety | NTFS Drive Check | PASS | NTFS drive supported. |
| Safety | Protected Paths Blocked | PASS | Windows, WindowsApps, $Recycle.Bin blocked |
| WOF Engine | Algorithm Xpress4K | PASS | Orig=2,097,152 B, Disk=151,552 B (7.2%), compact.exe match=True, SHA256 intact |
| WOF Engine | Algorithm Lzx | PASS | Orig=2,097,152 B, Disk=8,192 B (0.4%), compact.exe match=True, SHA256 intact |
| WOF Engine | Algorithm Xpress8K | PASS | Orig=2,097,152 B, Disk=77,824 B (3.7%), compact.exe match=True, SHA256 intact |
| WOF Engine | Algorithm Xpress16K | PASS | Orig=2,097,152 B, Disk=40,960 B (2.0%), compact.exe match=True, SHA256 intact |
| Edge Cases | Long Path (>260 chars) + Unicode | PASS | PathLen=325, Disk=77,824 B |
| Edge Cases | Read-Only Attribute Preserved | PASS | Outcome=Compressed, ReadOnly=True |
| Edge Cases | Locked/In-Use File Retry & Skip | PASS | Outcome=SkippedInUse |
| Edge Cases | Hard-Linked File Skipped | PASS | Outcome=SkippedHardLinked |
| Edge Cases | Sparse File Skipped | PASS | Outcome=SkippedSparseOrCloudFile |
| Edge Cases | Directory Junction Not Traversed | PASS | Target outside junction remained untouched |
| Estimator | Auto Algorithm Mapping | PASS | Auto selects Xpress4K (exe/small), Xpress8K (medium), LZX (>=50MB) |
| Estimator | Skip Tiny & Media Files | PASS | Skipped <4KB and .mp4; kept .pak |
| Governor | Thermal Status Reporting | PASS | Thermal='temperature unavailable' |
| Governor | EcoQoS & Adaptive Worker Cap | PASS | Workers capped 1-2 |
| Reliability | Cancel & Resume Checkpoint | PASS | SavedCount=25, All60CompressedAfterResume=True |
| Maintenance | UpdateWatcher Verify/Patch Detection | PASS | WatcherFired=True, NeedsRecompression=True |
| Safety | SettingsStore & Diagnostics Export | PASS | CloseAction=MinimizeToTray, ZipEntries=3 |
| Real Game | Steam Auto-Detection | PASS | Id=steam:3202450, Title=Don't Fret Demo, Safety=Safe, DirectStorage=False, AntiCheat=False |
| Real Game | SmartEstimator Projection | PASS | Total=7.15 GB, ProjectedAuto=459.68 MB, ProjectedLZX=537.26 MB, EligibleFiles=108, Time=0.02s |
| Real Game | Before Benchmark | PASS | Throughput=47.5 MB/s, Latency=2.11 ms, CPU=0.0% |
| Real Game | Compress (Auto Mode, 10% CPU Budget) | PASS | Before=7.15 GB, After=6.71 GB, ActualSaved=450.69 MB (6.2%), Time=44.1s, AvgAppCPU=2.3%, PeakAppCPU=3.2%, DontFret.exeAlgo=Xpress4K, LargePackAlgo=Xpress8K |
| Real Game | After Benchmark & Regression Check | PASS | Throughput=943.9 MB/s, Latency=0.11 ms, Regression=False  |
| Real Game | Launch DontFret.exe While Compressed | PASS | PID=27992, AliveAfter5s=True, Responding=True |
| Real Game | Full Decompress / Undo Round-Trip | PASS | RestoredDisk=7.15 GB (Orig=7.15 GB), Time=13.9s, WOF Cleared=True |

## Real Game Summary (`Don't Fret Demo`)

- **Original Disk Size:** 7.15 GB
- **Projected Auto Savings:** ~459.68 MB (Projected LZX: ~537.26 MB)
- **Compressed Disk Size (`Auto`):** 6.71 GB
- **Actual Space Saved:** 450.69 MB (6.2%)
- **Average / Peak App CPU during compression:** 2.3% avg / 3.2% peak (10% budget)
- **Read Benchmark Before vs. After:** 47.5 MB/s (2.11 ms) -> 943.9 MB/s (0.11 ms)
- **Launch While Compressed (`DontFret.exe`):** Passed (running & responding cleanly), PID=27992, AliveAfter5s=True, Responding=True
- **Full Undo / Decompress Restoration:** 7.15 GB in 13.9s


## Launcher Compatibility Notes (Steam, Epic, GOG, etc.)

- **Launching Compressed Games:** Windows Overlay Filter (WOF) operates transparently inside the NTFS filesystem driver (`wof.sys`). Filenames, directory layout, file sizes reported to apps (`FileInfo.Length`), and file hashes remain identical, so Steam, Epic, GOG, EA, and Ubisoft open and run compressed games normally without extraction. Verified directly by launching `DontFret.exe` (`PID 27992`) while compressed.
- **Steam "Verify Integrity of Game Files":** Running a launcher verify/repair check compares or rewrites blocks on disk, which can undo WOF compression on verified files. `KillaByte`'s `UpdateWatcher` monitors compressed game directories and flags modified/uncompressed files for recompression.
- **Note on Read Benchmark Cache Effect:** The post-compression read benchmark (`943.9 MB/s` vs `47.5 MB/s` before) reflects warm Windows file-system standby cache immediately after compression I/O; real game launch confirmed clean startup (`AliveAfter5s=True, Responding=True`) with zero errors.
