using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.CLI;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AssetStudio.StageB.Tests;

public sealed class StageBContractTests
{
    [Fact]
    public void SnapshotVisitsValidInvalidValidWithFixedTotal()
    {
        var source = new List<string> { "valid-a", "invalid", "valid-b" };
        var loaded = new List<string>();
        var visited = new List<string>();
        var reports = new List<(int Visited, int Total)>();
        var cleared = 0;
        var current = string.Empty;
        var result = AssetsHelper.ProcessFileSnapshot(
            source,
            file => { current = file; loaded.Add(file); if (file == "valid-a") source.Clear(); },
            () => current != "invalid",
            visited.Add,
            () => cleared++,
            (current, total, _, _) => reports.Add((current, total)));

        Assert.Equal(new[] { "valid-a", "valid-b" }, visited);
        Assert.Equal(new[] { "valid-a", "invalid", "valid-b" }, loaded);
        Assert.Equal(new AssetsHelper.FileProcessingStatistics(3, 3, 2, 1), result);
        Assert.Equal(3, cleared);
        Assert.All(reports, report => Assert.Equal(3, report.Total));
    }

    [Fact]
    public void SnapshotRejectsZeroInputAndZeroValid()
    {
        Assert.Throws<InvalidOperationException>(() => AssetsHelper.ProcessFileSnapshot(Array.Empty<string>(), _ => { }, () => true, _ => { }, () => { }));
        Assert.Throws<InvalidOperationException>(() => AssetsHelper.ProcessFileSnapshot(new[] { "invalid" }, _ => { }, () => false, _ => { }, () => { }));
    }

    [Fact]
    public async Task CompletionCommitsPayloadWithoutTemporaryFile()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var completion = Path.Combine(root, "done.json");
            await AssetMapCompletion.WriteAsync(completion, "asset-map", new AssetsHelper.AssetMapBuildResult(new AssetsHelper.FileProcessingStatistics(3, 3, 2, 1), 7));
            var json = JObject.Parse(await File.ReadAllTextAsync(completion));
            Assert.Equal("success", (string)json["status"]);
            Assert.Equal(3, (int)json["visited"]);
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExistingCompletionIsRejectedWithoutReplacement()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var completion = Path.Combine(root, "done.json");
            await File.WriteAllTextAsync(completion, "existing");
            await Assert.ThrowsAsync<IOException>(() => AssetMapCompletion.WriteAsync(completion, "asset-map", new AssetsHelper.AssetMapBuildResult(new AssetsHelper.FileProcessingStatistics(1, 1, 1, 0), 1)));
            Assert.Equal("existing", await File.ReadAllTextAsync(completion));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CompletionDirectoryIsRejected()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var completion = Path.Combine(root, "done.json");
            Directory.CreateDirectory(completion);
            await Assert.ThrowsAsync<IOException>(() => AssetMapCompletion.WriteAsync(completion, "asset-map", new AssetsHelper.AssetMapBuildResult(new AssetsHelper.FileProcessingStatistics(1, 1, 1, 0), 1)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WriterFailureAndRenameFailureLeaveNoFinalOutput()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var final = Path.Combine(root, "map.json");
            Assert.Throws<InvalidOperationException>(() => AssetsHelper.WriteAtomically(new List<(string Final, Action<string> Write)>
            {
                (final, _ => throw new InvalidOperationException("writer failed"))
            }));
            Assert.False(File.Exists(final));

            Assert.Throws<IOException>(() => AssetsHelper.WriteAtomically(new List<(string Final, Action<string> Write)>
            {
                (final, temporary => File.WriteAllText(temporary, "data"))
            }, (_, _) => throw new IOException("rename failed")));
            Assert.False(File.Exists(final));
            Assert.Empty(TemporaryFiles(root));

            var first = Path.Combine(root, "first.map");
            var second = Path.Combine(root, "second.map");
            var moveCount = 0;
            Assert.Throws<IOException>(() => AssetsHelper.WriteAtomically(new List<(string Final, Action<string> Write)>
            {
                (first, temporary => File.WriteAllText(temporary, "first")),
                (second, temporary => File.WriteAllText(temporary, "second"))
            }, (source, target) =>
            {
                if (++moveCount == 2) throw new IOException("second rename failed");
                File.Move(source, target);
            }));
            Assert.False(File.Exists(first));
            Assert.False(File.Exists(second));
            Assert.Empty(TemporaryFiles(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AtomicWriterDoesNotPublishBeforeWriterCompletes()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var final = Path.Combine(root, "gate.map");
            var entered = new TaskCompletionSource();
            var release = new TaskCompletionSource();
            var task = Task.Run(() => AssetsHelper.WriteAtomically(new List<(string Final, Action<string> Write)>
            {
                (final, temporary => { entered.SetResult(); release.Task.GetAwaiter().GetResult(); File.WriteAllText(temporary, "data"); })
            }));
            await entered.Task;
            Assert.False(File.Exists(final));
            release.SetResult();
            await task;
            Assert.True(File.Exists(final));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void AtomicWriterRejectsDirectoryAndDuplicateTargetsAndUnsafeNames()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var final = Path.Combine(root, "map.json");
            Directory.CreateDirectory(final);
            Assert.Throws<IOException>(() => AssetsHelper.WriteAtomically(new List<(string Final, Action<string> Write)> { (final, _ => { }) }));
            Assert.Throws<InvalidOperationException>(() => AssetsHelper.WriteAtomically(new List<(string Final, Action<string> Write)> { (Path.Combine(root, "a"), _ => { }), (Path.Combine(root, "a"), _ => { }) }));
            Assert.Throws<ArgumentException>(() => AssetsHelper.ValidateMapName("..\\escape"));
            Assert.Throws<ArgumentException>(() => AssetsHelper.ValidateMapName(".."));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void StrictLoaderErrorSeamThrowsWithContext()
    {
        var error = Assert.Throws<InvalidDataException>(() => AssetsManager.ThrowIfConfigured(true, "corrupt asset", new EndOfStreamException()));
        Assert.Contains("corrupt asset", error.Message);
        AssetsManager.ThrowIfConfigured(false, "ignored in permissive mode", new EndOfStreamException());
    }

    [Fact]
    public void StrictLoaderFailureRestoresGlobalStateAndReleasesInput()
    {
        var root = NewTemporaryDirectory();
        var input = Path.Combine(root, "invalid.assets");
        var corruptSerializedFile = new byte[20];
        corruptSerializedFile[7] = 20;
        corruptSerializedFile[11] = 9;
        corruptSerializedFile[15] = 20;
        File.WriteAllBytes(input, corruptSerializedFile);
        var previousLoggerSilent = Logger.Silent;
        var previousProgressSilent = Progress.Silent;
        var manager = new AssetsManager { Silent = true, SkipProcess = true, ThrowOnError = true, Game = GameManager.GetGame("Normal") };
        try
        {
            Assert.Throws<InvalidDataException>(() => manager.LoadFiles(input));
            Assert.Equal(previousLoggerSilent, Logger.Silent);
            Assert.Equal(previousProgressSilent, Progress.Silent);
            Assert.Empty(manager.importFiles);
            Assert.Empty(manager.importFilesHash);
            Assert.Empty(manager.noexistFiles);
            Assert.Empty(manager.assetsFileListHash);
            using var exclusive = new FileStream(input, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            manager.Clear();
            Logger.Silent = previousLoggerSilent;
            Progress.Silent = previousProgressSilent;
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void StrictExportRejectsSkippedOutputWhileLegacyModeAllowsIt()
    {
        Studio.ValidateExportResult(false, false, "legacy");
        var error = Assert.Throws<InvalidOperationException>(() => Studio.ValidateExportResult(false, true, "Texture2D:sample"));
        Assert.Contains("Texture2D:sample", error.Message);
    }

    [Theory]
    [InlineData(MapOpType.AssetMap, false, "asset-map")]
    [InlineData(MapOpType.AssetMap, true, "canonical-map")]
    [InlineData(MapOpType.Both, false, "both")]
    [InlineData(MapOpType.All, false, "all")]
    public void CompletionOperationPreservesExecutedMode(MapOpType mapOp, bool canonicalMap, string expected)
    {
        Assert.Equal(expected, Program.GetCompletionOperation(mapOp, canonicalMap));
    }

    [Fact]
    public void CanonicalOutputsMustStayOutsideInputRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"canonical-root-{Guid.NewGuid():N}");
        Program.EnsureOutsideCanonicalInput(root, Path.Combine(Path.GetDirectoryName(root), "output"), "output");
        Assert.Throws<ArgumentException>(() => Program.EnsureOutsideCanonicalInput(root, Path.Combine(root, "output"), "output"));
        Assert.Throws<ArgumentException>(() => Program.EnsureOutsideCanonicalInput(root, root, "completion"));
    }

    private static string NewTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"assetstudio-stageb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static IEnumerable<string> TemporaryFiles(string root) => Directory.EnumerateFiles(root, "*", new EnumerationOptions { AttributesToSkip = 0 }).Where(path => path.EndsWith(".tmp", StringComparison.Ordinal));
}
