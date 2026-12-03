# KillaByte v1.1 Verification Report

- **Generated:** 2026-12-03 17:38:22
- **Target OS:** Microsoft Windows NT 10.0.26200.0
- **Test Sandbox:** `g:\KillaByte\TEST`
- **Real Steam Game Tested:** `g:\SteamLibrary\steamapps\common\Don't Fret Demo`
- **Summary:** 29 / 29 checks passed

## Detailed Check Results

| Category | Feature / Check | Result | Measured Details |
|---|---|---|---|
| Safety | WOF OS Support | PASS | Windows Build >= 10240 (10.0.26200.0) |
| Safety | NTFS Drive Check | PASS | NTFS drive supported. |
| Safety | Protected Paths Blocked | PASS | Windows, WindowsApps, $Recycle.Bin blocked |
| Volume | Cluster Size & Media Detection | PASS | DriveG=Ssd, Cluster=4096 B, FixedNtfsCount=5 |
| WOF Engine | Algorithm Xpress4K | PASS | Orig=2,097,152 B, Disk=151,552 B (7.2%), compact.exe=True, SHA256 intact |
| WOF Engine | Algorithm Lzx | PASS | Orig=2,097,152 B, Disk=8,192 B (0.4%), compact.exe=True, SHA256 intact |
| WOF Engine | Algorithm Xpress8K | PASS | Orig=2,097,152 B, Disk=77,824 B (3.7%), compact.exe=True, SHA256 intact |
| WOF Engine | Algorithm Xpress16K | PASS | Orig=2,097,152 B, Disk=40,960 B (2.0%), compact.exe=True, SHA256 intact |
| WOF Engine | Legacy LZNT1 to WOF Upgrade | PASS | HadLZNT1=True, UpgradedAlgo=Xpress8K, LegacyAttrCleared=True |
| Edge Cases | Long Path (>260 chars) + Unicode | PASS | PathLen=325 |
| Edge Cases | Read-Only Attribute Preserved | PASS | Outcome=Compressed |
| Edge Cases | Locked/In-Use File Retry & Skip | PASS | Outcome=SkippedInUse |
| Edge Cases | Hard-Linked File Skipped | PASS | Outcome=SkippedHardLinked |
| Edge Cases | Sparse File Skipped | PASS | Outcome=SkippedSparseOrCloudFile |
| Edge Cases | Directory Junction Not Traversed | PASS | Outside target untouched |
| Estimator | Multi-Offset Entropy & Magic Pre-Screen | PASS | FakeHeaderMixedEntropy=7.99, MixedWorthIt=False, ZstdMagic=True |
| Estimator | Adaptive LZX Escalation & Role Tiering | PASS | NoGain=Xpress8K, +18%Gain=Lzx, UnusedLang=Lzx, SkipExeFlag=True |
| Audit & Manifest | SSD Minimum Cutoff, Parallel Worker, Audit & Offline Verify Detection | PASS | WOF=1/2, PackedSkipped=True, OfflineResetDetected=1 |
| Reliability | Cancel & Resume Checkpoint | PASS | SavedCount=25, All60Compressed=True |
| Governor | Multi-Source Thermal Sensor Probe | PASS | Thermal='28°C (Win32)' |
| Updater | Version Comparison Check | PASS | v1.1.0 > v1.0.0 |
| Inspector | Per-Extension Breakdown Inspection | PASS | ExtensionsReported=1 |
| Real Game | Steam Auto-Detection & Volume Profiling | PASS | Id=steam:3202450, Title=Don't Fret Demo, DriveMedia=Ssd, Cluster=4096 B, Safety=Safe |
| Real Game | Multi-Offset SmartEstimator & Extension Breakdown | PASS | Total=7.15 GB, ProjAuto=350.73 MB, ProjLZX=414.63 MB, TopExt=.ucas (Compressible (Xpress8K)), Time=0.59s |
| Real Game | Before Read Benchmark | PASS | Throughput=743.0 MB/s, Latency=0.13 ms |
| Real Game | Compress (v1.1 Parallel SSD + Worth-It Threshold + Audit + Manifest) | PASS | Before=7.15 GB, After=6.74 GB, ActualSaved=421.73 MB, Time=13.4s, AvgCPU=6.0%, PeakCPU=9.0%, WOF=94/186 (51%) |
| Real Game | After Benchmark & Regression Check | PASS | Throughput=1037.5 MB/s, Latency=0.10 ms, Regression=False |
| Real Game | Cold Launch Benchmark While Compressed (DontFret.exe) | PASS | ReadyIn=12.07s, Responded=True |
| Real Game | Full Decompress / Undo & Manifest Cleanup | PASS | RestoredDisk=7.15 GB, RemainingWofFiles=0, Time=10.1s |

## Don't Fret Demo (`v1.1` Engine Summary)

- **Drive:** Ssd, Cluster Size: 4096 B
- **Original Disk Size:** 7.15 GB
- **Projected Auto / LZX:** ~350.73 MB / ~414.63 MB
- **Compressed Disk Size (`Auto` + `8%` SSD Cutoff):** 6.74 GB (421.73 MB saved in 13.4s)
- **Observed App CPU:** 6.0% avg / 9.0% peak (15% budget)
- **WOF Audit:** 94/186 files WOF-compressed (51%), legacy LZNT1: 0
- **Cold Launch While Compressed (`DontFret.exe`):** Ready in 12.07s (Responded=True)
- **Full Undo / Decompress:** Restored 7.15 GB in 10.1s (Remaining WOF files: 0)
