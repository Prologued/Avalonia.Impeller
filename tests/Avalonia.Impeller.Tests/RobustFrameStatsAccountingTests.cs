using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Robust（2026-11-21，健壮性车道）——ImpellerFrameStats 的记账算术（纯 CPU）。
//
// PerfHarnessStatsTests 已有基础用例；这组钉的是审计中确认过的三个脆弱点：
//   * 滚动窗口回绕后的"最旧优先"拷贝数学（_windowNext - count 的模运算）——
//     窗口装满后再灌 600 帧，p50/p95/avg 必须正好等于**后 600 帧**的分布
//     （错一位就是把最老的帧当最新的报）；
//   * bucket 与 lifetime 的分工：Flush 清 bucket、lifetime 只增；
//   * 并发 Record 的原子性：8 线程共 2000 次 Record，Snapshot.Frames 必须一帧
//     不丢（锁丢帧 = 报告系统性低估）。
// 每个用例 ResetForTests 起步、收尾（计时器也在 Reset 里 Dispose——否则
// 5s tick 会偷走下一个用例的 bucket）。
//
// fix-2（2026-11-22）：本类与 ImpellerFrameStatsTests（PerfHarnessStatsTests.cs）
// 共用 "Impeller FrameStats Serial" 串行集合——被测对象是进程级静态，两个类
// 并行时互相 Reset/改 ReportPath，集成期实测 4 条误红（详见该文件的说明块）。
// ============================================================================

[Collection("Impeller FrameStats Serial")]
public sealed class RobustFrameStatsAccountingTests : IDisposable
{
    public RobustFrameStatsAccountingTests()
    {
        ImpellerFrameStats.ResetForTests();
        ImpellerFrameStats.Enabled = true;
        ImpellerFrameStats.ReportPath = Path.Combine(Path.GetTempPath(), $"robust-frame-stats-{Guid.NewGuid():N}.log");
    }

    public void Dispose()
    {
        ImpellerFrameStats.ResetForTests();
        try
        {
            var path = ImpellerFrameStats.ReportPath;
            ImpellerFrameStats.ReportPath = null;
            if (path is not null && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 清理尽力而为。
        }
    }

    [Fact]
    public void FlushBeforeAnySample_ReturnsNull()
    {
        Assert.Null(ImpellerFrameStats.Flush());
    }

    [Fact]
    public void KnownDistribution_ReportsExactNearestRankPercentiles()
    {
        for (var i = 1; i <= 100; i++)
            ImpellerFrameStats.Record(i, 0);

        var line = ImpellerFrameStats.Flush();
        Assert.NotNull(line);
        Assert.True(line.Contains("count=100", StringComparison.Ordinal));
        Assert.True(line.Contains("window=100", StringComparison.Ordinal));
        Assert.True(line.Contains("avg=50.50ms", StringComparison.Ordinal));
        Assert.True(line.Contains("p50=50.00ms", StringComparison.Ordinal));  // nearest-rank: 第 50 个
        Assert.True(line.Contains("p95=95.00ms", StringComparison.Ordinal));  // nearest-rank: 第 95 个
        Assert.True(line.Contains("max=100.00ms", StringComparison.Ordinal));
        Assert.True(line.Contains("bucketFrames=100", StringComparison.Ordinal));
    }

    [Fact]
    public void FullWindowWrap_ReportsTheLast600FramesNotTheFirst()
    {
        // 1..600 灌满窗口，再灌 601..1200——窗口必须只剩后 600 帧（601..1200）。
        for (var i = 1; i <= 600; i++)
            ImpellerFrameStats.Record(i, 0);
        for (var i = 601; i <= 1200; i++)
            ImpellerFrameStats.Record(i, 0);

        var line = ImpellerFrameStats.Flush();
        Assert.NotNull(line);
        Assert.True(line.Contains("count=1200", StringComparison.Ordinal));   // lifetime 计满
        Assert.True(line.Contains("window=600", StringComparison.Ordinal));
        Assert.True(line.Contains("avg=900.50ms", StringComparison.Ordinal)); // 601..1200 的均值
        Assert.True(line.Contains("p50=900.00ms", StringComparison.Ordinal));
        Assert.True(line.Contains("p95=1170.00ms", StringComparison.Ordinal)); // 第 570 个 = 601+569
        Assert.True(line.Contains("max=1200.00ms", StringComparison.Ordinal));
    }

    [Fact]
    public void Flush_ClearsBucket_KeepsLifetime()
    {
        for (var i = 0; i < 5; i++)
            ImpellerFrameStats.Record(10, 5);

        var first = ImpellerFrameStats.Flush();
        Assert.NotNull(first);
        Assert.True(first.Contains("bucketFrames=5", StringComparison.Ordinal));

        var second = ImpellerFrameStats.Flush();
        Assert.NotNull(second);
        Assert.True(second.Contains("count=5", StringComparison.Ordinal));           // lifetime 仍在
        Assert.True(second.Contains("bucketFrames=0", StringComparison.Ordinal));    // bucket 已清

        var (frames, totalMs, presentMs) = ImpellerFrameStats.Snapshot();
        Assert.Equal(5, frames);
        Assert.True(Math.Abs(totalMs - 50.0) < 1e-9, $"totalMs={totalMs}");
        Assert.True(Math.Abs(presentMs - 25.0) < 1e-9, $"presentMs={presentMs}");
    }

    [Fact]
    public void ConcurrentRecord_LosesNoFrames()
    {
        const int threads = 8;
        const int perThread = 250;
        var start = new System.Threading.ManualResetEventSlim(false);
        var runners = new System.Threading.Thread[threads];
        for (var t = 0; t < threads; t++)
        {
            runners[t] = new System.Threading.Thread(() =>
            {
                start.Wait();
                for (var i = 0; i < perThread; i++)
                    ImpellerFrameStats.Record(1.0, 0.5);
            });
            runners[t].Start();
        }

        start.Set();
        foreach (var runner in runners)
            runner.Join();

        var (frames, totalMs, presentMs) = ImpellerFrameStats.Snapshot();
        Assert.Equal(threads * perThread, frames);
        Assert.True(Math.Abs(totalMs - threads * perThread) < 1e-9, $"totalMs={totalMs}");
        Assert.True(Math.Abs(presentMs - threads * perThread / 2.0) < 1e-9, $"presentMs={presentMs}");

        var line = ImpellerFrameStats.Flush();
        Assert.NotNull(line);
        Assert.True(line.Contains($"count={threads * perThread}", StringComparison.Ordinal));
        Assert.True(line.Contains("window=600", StringComparison.Ordinal)); // 2000 > 600 → 窗口封顶
    }

    [Fact]
    public void ReportPath_BareFileName_FlushStillWritesTheLineFile()
    {
        // Robust 修复：裸文件名的 GetDirectoryName 为 ""——基线 CreateDirectory("")
        // 抛 ArgumentException 被吞，文件永远写不出（静默失败）。修复后直接写 CWD
        // 不可靠（测试宿主 CWD 不可假设），这里只钉"Flush 仍返回行、不抛"，
        // 文件落点由带目录的 ReportPath 用例覆盖。
        var bare = $"robust-frame-stats-bare-{Guid.NewGuid():N}.log";
        var saved = ImpellerFrameStats.ReportPath;
        try
        {
            ImpellerFrameStats.ReportPath = bare;
            ImpellerFrameStats.Record(5, 1);
            var line = ImpellerFrameStats.Flush();
            Assert.NotNull(line);
            Assert.True(line.Contains("count=1", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerFrameStats.ReportPath = saved;
            try
            {
                var path = Path.Combine(Environment.CurrentDirectory, bare);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void WritesReportFile_WhenDirectoryExistsAfterFlush()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"robust-frame-stats-dir-{Guid.NewGuid():N}");
        var file = Path.Combine(dir, "stats.log");
        Directory.CreateDirectory(dir);
        var saved = ImpellerFrameStats.ReportPath;
        try
        {
            ImpellerFrameStats.ReportPath = file;
            ImpellerFrameStats.Record(7, 3);
            var line = ImpellerFrameStats.Flush();
            Assert.NotNull(line);
            Assert.True(File.Exists(file), "frame-stats 文件应已写出");
            var content = File.ReadAllText(file);
            Assert.True(content.Contains("frame-stats count=1", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerFrameStats.ReportPath = saved;
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }
}
