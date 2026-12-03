using System.Security.Cryptography;
using KillaByte.Core.Engine;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;
using KillaByte.Core.Scanner;

namespace KillaByte.Tests;

public class KillaByteTests
{
    [Fact]
    public void PathSafety_BlocksSystemAndWindowsApps()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(PathSafety.IsSystemOrProtectedPath(winDir));
        Assert.True(PathSafety.IsSystemOrProtectedPath(Path.Combine(winDir, "System32")));
        Assert.False(PathSafety.IsSystemOrProtectedPath(@"C:\Games\MyGame"));
    }

    [Fact]
    public void PathSafety_DetectsNtfsOnWorkspaceDrive()
    {
        var check = PathSafety.CheckDriveCompatibility(AppContext.BaseDirectory);
        Assert.True(check.IsSupported);
        Assert.Equal("NTFS", check.FileSystem, ignoreCase: true);
    }

    [Fact]
    public void SmartEstimator_SkipsTinyAndMediaFiles()
    {
        Assert.True(SmartEstimator.ShouldSkipFile("tiny.txt", 1024));
        Assert.True(SmartEstimator.ShouldSkipFile("cutscene.mp4", 50_000_000));
        Assert.True(SmartEstimator.ShouldSkipFile("music.ogg", 10_000_000));
        Assert.False(SmartEstimator.ShouldSkipFile("textures.pak", 50_000_000));
        Assert.True(SmartEstimator.ShouldSkipFile("custom.pak", 50_000_000, [".pak"]));
    }

    [Fact]
    public void GameScanner_DetectsDirectStorageAndAntiCheat()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "KillaByteTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dsFile = Path.Combine(tempDir, "dstorage.dll");
            File.WriteAllText(dsFile, "stub");
            Assert.True(GameScanner.HasDirectStorage(tempDir));

            var game = new GameInfo
            {
                Id = "test:1",
                Title = "DirectStorage Test Game",
                InstallPath = tempDir,
                Launcher = LauncherType.Manual
            };
            GameScanner.ClassifyGameSafety(game);
            Assert.True(game.IsDirectStorage);
            Assert.Equal(SafetyStatus.NotRecommended, game.Safety);

            File.Delete(dsFile);
            File.WriteAllText(Path.Combine(tempDir, "EasyAntiCheat_EOS.dll"), "stub");
            var acGame = new GameInfo
            {
                Id = "test:2",
                Title = "AntiCheat Test Game",
                InstallPath = tempDir,
                Launcher = LauncherType.Manual
            };
            GameScanner.ClassifyGameSafety(acGame);
            Assert.True(acGame.HasAntiCheat);
            Assert.Equal("Easy Anti-Cheat", acGame.AntiCheatEngine);
            Assert.Equal(SafetyStatus.NotRecommended, acGame.Safety);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WofEngine_RealNtfsCompressAndDecompress_PreservesIntegrityAndSavesSpace()
    {
        var driveCheck = PathSafety.CheckDriveCompatibility(Path.GetTempPath());
        if (!driveCheck.IsSupported)
        {
            return; // Only runs on NTFS temp drives
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "KillaByteWofTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var filePath = Path.Combine(tempDir, "compressible_资产_αβγ.bin");
            byte[] payload = new byte[512 * 1024];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i % 16); // Highly compressible pattern
            }
            await File.WriteAllBytesAsync(filePath, payload);
            File.SetAttributes(filePath, FileAttributes.ReadOnly);
            byte[] originalHash = SHA256.HashData(payload);

            var engine = new WofEngine();
            var compressRes = await engine.CompressFileAsync(filePath, WofAlgorithm.Xpress8K, CancellationToken.None);

            Assert.Equal(FileCompressionOutcome.Compressed, compressRes.Outcome);
            Assert.True(compressRes.SizeOnDisk < compressRes.OriginalSize);
            Assert.True(WofEngine.TryGetCompressionState(filePath, out var detectedAlgo));
            Assert.Equal(WofAlgorithm.Xpress8K, detectedAlgo);
            Assert.True(File.GetAttributes(filePath).HasFlag(FileAttributes.ReadOnly));

            byte[] readWhileCompressedHash = SHA256.HashData(await File.ReadAllBytesAsync(filePath));
            Assert.Equal(originalHash, readWhileCompressedHash);

            var decompressRes = await engine.DecompressFileAsync(filePath, CancellationToken.None);
            Assert.True(decompressRes.Outcome == FileCompressionOutcome.Decompressed, $"Expected Decompressed, got {decompressRes.Outcome}: {decompressRes.ErrorMessage}");
            Assert.False(WofEngine.TryGetCompressionState(filePath, out _));

            byte[] readAfterDecompressHash = SHA256.HashData(await File.ReadAllBytesAsync(filePath));
            Assert.Equal(originalHash, readAfterDecompressHash);
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(tempDir))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OperationJournal_SettingsAndHistory_PersistCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "KillaByteStores_" + Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new OperationJournal(tempDir);
            Assert.False(journal.DidCrashLastRun());
            journal.MarkAppStarted();
            Assert.True(journal.DidCrashLastRun());

            var state = new JournalState
            {
                GameId = "steam:123",
                GameTitle = "Test Game",
                InstallPath = @"C:\Games\Test",
                IsDecompressing = false,
                Algorithm = WofAlgorithm.Xpress8K
            };
            state.CompletedFiles.Add(@"C:\Games\Test\data.bin");
            journal.SaveJournal(state);

            var loaded = journal.LoadJournal("steam:123");
            Assert.NotNull(loaded);
            Assert.Contains(@"C:\Games\Test\data.bin", loaded!.CompletedFiles);
            journal.MarkAppCleanExit();
            Assert.False(journal.DidCrashLastRun());

            var settingsStore = new SettingsStore(tempDir);
            var settings = new AppSettings { CpuCapPercent = 15.0, Schedule = ScheduleMode.ManualOnly };
            settingsStore.Save(settings);
            var loadedSettings = settingsStore.Load();
            Assert.Equal(15.0, loadedSettings.CpuCapPercent);
            Assert.Equal(ScheduleMode.ManualOnly, loadedSettings.Schedule);

            var historyStore = new GameHistoryStore(tempDir);
            historyStore.AppendEntry("steam:123", new GameHistoryEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Action = "Benchmark",
                ReadThroughputMbPerSec = 500.0
            });
            var history = historyStore.LoadHistory("steam:123");
            Assert.Single(history);

            var (hasReg, _) = BenchmarkRunner.EvaluateRegression(history[0], new BenchmarkResult(300.0, 2.0, 5.0, 10));
            Assert.True(hasReg);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ResourceGovernor_CapsWorkersConservatively()
    {
        Assert.Equal(1, ResourceGovernor.GetAdaptiveWorkerCount(10.0));
        Assert.InRange(ResourceGovernor.GetAdaptiveWorkerCount(25.0), 1, 2);
    }

    [Fact]
    public async Task CompressionJobRunner_CompressesAndDecompressesFolder_WithManualOverride()
    {
        var driveCheck = PathSafety.CheckDriveCompatibility(Path.GetTempPath());
        if (!driveCheck.IsSupported) return;

        var rootDir = Path.Combine(Path.GetTempPath(), "KillaByteRunner_" + Guid.NewGuid().ToString("N"));
        var gameDir = Path.Combine(rootDir, "Game");
        var dataDir = Path.Combine(rootDir, "AppData");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            var binPath = Path.Combine(gameDir, "level01.pak");
            byte[] data = new byte[256 * 1024];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 8);
            await File.WriteAllBytesAsync(binPath, data);
            var skipMedia = Path.Combine(gameDir, "intro.mp4");
            await File.WriteAllBytesAsync(skipMedia, new byte[16 * 1024]);

            var game = new GameInfo
            {
                Id = "test:runner",
                Title = "Runner Game",
                InstallPath = gameDir,
                Launcher = LauncherType.Manual
            };

            var settings = new AppSettings
            {
                Schedule = ScheduleMode.IdleOnly,
                AutoPauseOnFullscreen = false,
                AutoPauseOnBattery = false,
                AutoPauseOnThermal = false,
                AutoPauseOnWindowsUpdate = false,
                CpuCapPercent = 50.0,
                IoLimitMbPerSec = 0
            };

            var journal = new OperationJournal(dataDir);
            var history = new GameHistoryStore(dataDir);
            var runner = new CompressionJobRunner(journal, history);
            var progress = new Progress<CompressionProgress>(_ => { });

            await runner.RunGameJobAsync(game, decompress: false, CompressionPreference.Xpress4K, settings, progress, CancellationToken.None, isManualOverride: true);

            Assert.True(game.IsAlreadyCompressed);
            Assert.True(WofEngine.TryGetCompressionState(binPath, out var algo));
            Assert.Equal(WofAlgorithm.Xpress4K, algo);
            Assert.False(WofEngine.TryGetCompressionState(skipMedia, out _));

            await runner.RunGameJobAsync(game, decompress: true, CompressionPreference.Xpress4K, settings, progress, CancellationToken.None, isManualOverride: true);
            Assert.False(game.IsAlreadyCompressed);
            Assert.False(WofEngine.TryGetCompressionState(binPath, out _));
            Assert.Equal(2, history.LoadHistory(game.Id).Count);
        }
        finally
        {
            Directory.Delete(rootDir, recursive: true);
        }
    }

    [Fact]
    public void AutoAlgorithm_AndDefaults_MatchPolicy()
    {
        var defaults = new AppSettings();
        Assert.Equal(CompressionPreference.Auto, defaults.PreferredAlgorithm);
        Assert.Equal(ScheduleMode.IdleOnly, defaults.Schedule);
        Assert.False(defaults.CreateDesktopShortcut);
        Assert.Equal(CloseBehavior.Ask, defaults.CloseAction);

        Assert.Equal(WofAlgorithm.Xpress4K, SmartEstimator.RecommendAlgorithmForFile("game.exe", 12 * 1024 * 1024, CompressionPreference.Auto));
        Assert.Equal(WofAlgorithm.Xpress8K, SmartEstimator.RecommendAlgorithmForFile("textures.pak", 10 * 1024 * 1024, CompressionPreference.Auto));
        Assert.Equal(WofAlgorithm.Lzx, SmartEstimator.RecommendAlgorithmForFile("world.pak", 80L * 1024 * 1024, CompressionPreference.Auto));
        Assert.Equal(WofAlgorithm.Xpress16K, SmartEstimator.RecommendAlgorithmForFile("world.pak", 80L * 1024 * 1024, CompressionPreference.Xpress16K));
    }

    [Fact]
    public void AutoScheduler_RejectsUnsafeOrExcludedGames_AndRelaxesVerifiedAntiCheat()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "KillaByteAC_" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(tempDir, "AppData");
        var gameDir = Path.Combine(tempDir, "Game");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(gameDir);

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "EasyAntiCheat_EOS.dll"), "stub");
            var history = new GameHistoryStore(dataDir);

            var acGame = new GameInfo
            {
                Id = "test:ac",
                Title = "AC Game",
                InstallPath = gameDir,
                Launcher = LauncherType.Manual
            };

            GameScanner.ClassifyGameSafety(acGame, history);
            Assert.Equal(SafetyStatus.NotRecommended, acGame.Safety);
            Assert.False(AutoScheduler.IsEligibleForAuto(acGame));

            // Record compression + post-compression benchmark history
            history.AppendEntry(acGame.Id, new GameHistoryEntry { TimestampUtc = DateTime.UtcNow.AddMinutes(-5), Action = "Compress", Algorithm = WofAlgorithm.Xpress8K });
            history.AppendEntry(acGame.Id, new GameHistoryEntry { TimestampUtc = DateTime.UtcNow, Action = "Benchmark", ReadThroughputMbPerSec = 420.0 });

            GameScanner.ClassifyGameSafety(acGame, history);
            Assert.Equal(SafetyStatus.Safe, acGame.Safety);
            Assert.True(acGame.AntiCheatVerifiedSafe);
            Assert.True(AutoScheduler.IsEligibleForAuto(acGame));

            acGame.IsExcluded = true;
            Assert.False(AutoScheduler.IsEligibleForAuto(acGame));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task V11Engine_EntropyPreScreen_ManifestDetection_Audit_AndLegacyUpgrade_Work()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "KillaByteV11_" + Guid.NewGuid().ToString("N"));
        var gameDir = Path.Combine(tempDir, "Game");
        var dataDir = Path.Combine(tempDir, "AppData");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            // 1. High-entropy incompressible file skipped by multi-offset probe
            var randomFile = Path.Combine(gameDir, "random_packed.bin");
            byte[] randBytes = RandomNumberGenerator.GetBytes(512 * 1024);
            await File.WriteAllBytesAsync(randomFile, randBytes);
            var probeRand = await SmartEstimator.ProbeFileMultiOffsetAsync(randomFile, randBytes.Length, CancellationToken.None);
            Assert.True(probeRand.MaxEntropyBitsPerByte > 7.85);
            Assert.False(SmartEstimator.IsWorthCompressing(probeRand, 8.0));

            // 2. Unused language pack prioritized for LZX, and executable skipped when configured
            Assert.True(SmartEstimator.IsUnusedLanguagePack(@"C:\Games\Test\audio_fr.pck"));
            Assert.Equal(WofAlgorithm.Lzx, SmartEstimator.RecommendAlgorithmForFile(@"C:\Games\Test\audio_fr.pck", 8 * 1024 * 1024, CompressionPreference.Auto));
            Assert.True(SmartEstimator.ShouldSkipFile("game.exe", 5_000_000, skipExecutablesAndShaders: true));

            // 3. Compressible file + Audit + Manifest offline change check
            var goodFile = Path.Combine(gameDir, "assets_text.dat");
            byte[] goodBytes = new byte[512 * 1024];
            for (int i = 0; i < goodBytes.Length; i++) goodBytes[i] = (byte)(i % 10);
            await File.WriteAllBytesAsync(goodFile, goodBytes);

            var wof = new WofEngine();
            var cRes = await wof.CompressFileAsync(goodFile, WofAlgorithm.Xpress8K, CancellationToken.None);
            Assert.Equal(FileCompressionOutcome.Compressed, cRes.Outcome);

            var audit = await CompressionAudit.AuditGameAsync(gameDir, CancellationToken.None);
            Assert.Equal(2, audit.TotalFiles);
            Assert.Equal(1, audit.WofCompressedFiles);
            Assert.True(audit.SpaceSavedBytes > 0);

            var manifestStore = new GameManifestStore(dataDir);
            manifestStore.SavePostCompressionManifest("test:v11", gameDir);
            var cleanCheck = manifestStore.CheckOfflineChanges("test:v11", gameDir);
            Assert.True(cleanCheck.HadManifest);
            Assert.Equal(0, cleanCheck.ChangedOrAddedCount + cleanCheck.UncompressedResetCount);

            // Simulate offline Steam Verify resetting goodFile to uncompressed with same size
            await wof.DecompressFileAsync(goodFile, CancellationToken.None);
            var resetCheck = manifestStore.CheckOfflineChanges("test:v11", gameDir);
            Assert.True(resetCheck.ChangedOrAddedCount + resetCheck.UncompressedResetCount >= 1);

            // 4. Cluster size, drive media, and version compare
            Assert.True(VolumeInspector.GetClusterSizeBytes(tempDir) >= 512);
            Assert.True(AppUpdateChecker.IsNewerVersion("1.0.0", "v1.1.0"));
            Assert.False(AppUpdateChecker.IsNewerVersion("1.1.0", "v1.0.0"));

            // 5. Huge file (>100MB) with 4% saving passes IsWorthCompressing
            Assert.True(SmartEstimator.IsWorthCompressing(new FileSampleMetrics(0.04, 0.05, 6.2, false), 8.0, 2L * 1024 * 1024 * 1024));

            // 6. Sparse >2GB file probe must not overflow Int32 or fabricate 12% savings
            var sparseBig = Path.Combine(tempDir, "big_sparse.bin");
            using (var fs = File.Create(sparseBig))
            {
                fs.SetLength(2_500_000_000L);
            }
            var bigProbe = await SmartEstimator.ProbeFileMultiOffsetAsync(sparseBig, 2_500_000_000L, CancellationToken.None);
            Assert.True(bigProbe.MaxEntropyBitsPerByte < 1.0); // Zeros, did not throw OverflowException
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
