using System.Globalization;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// ImpellerFrameStats 的门禁（2026-11-19 perf 批次）。
//
// 这些不是性能断言（性能数字会随宿主负载抖动），而是**测量工具本身**的
// 正确性断言：百分位取的是哪个样本、bucket 是否在 flush 后清零、报告行是不是
// 能被脚本用正则读出来。一条"工具在撒谎"的 harness 比没有 harness 更糟：
// 报告里的 p95 会被当成后端差异，实际是取整/顺序 bug。
//
// fix-2（2026-11-22）：ImpellerFrameStats 是**进程级静态**（窗口/bucket/lifetime/
// Enabled/ReportPath 全局共享）。RobustFrameStatsAccountingTests（健壮性车道
// 新增）与本类同时改动这份全局状态——两个类分属不同集合时 xUnit 并行跑，
// 一个类的 ResetForTests 会清掉另一个类刚灌的样本、ReportPath 会被对方换成
// 自己的临时文件：集成期实测 4 条误红（window=1/count=1/avg=7.00ms 是对方
// 的 7ms 样本串了进来，Flush 返回 null 是窗口被并行 Reset 清空）。
// 两个类共用一个 DisableParallelization 串行集合——这是全局状态测试的
// 义务，不是性能优化。
// ============================================================================

[CollectionDefinition("Impeller FrameStats Serial", DisableParallelization = true)]
public sealed class ImpellerFrameStatsSerialCollectionDefinition { }

[Collection("Impeller FrameStats Serial")]
public class ImpellerFrameStatsTests
{
    [Fact]
    public void Percentile_UsesNearestRank_OnTheSortedWindow()
    {
        ImpellerFrameStats.Enabled = true;
        ImpellerFrameStats.ReportPath = null; // no file: this test is pure math
        ImpellerFrameStats.ResetForTests();
        ImpellerFrameStats.Enabled = true;
        ImpellerFrameStats.ReportPath = "";

        try
        {
            // 1..100 → p50 must land on 50, p95 on 95 (nearest rank), not the
            // interpolated 50.5/95.05 some percentile definitions produce.
            for (var i = 1; i <= 100; i++)
                ImpellerFrameStats.Record(i, i / 2.0);

            var line = ImpellerFrameStats.Flush();
            Assert.NotNull(line);
            Assert.True(line.Contains("p50=50.00ms", StringComparison.Ordinal));
            Assert.True(line.Contains("p95=95.00ms", StringComparison.Ordinal));
            Assert.True(line.Contains("max=100.00ms", StringComparison.Ordinal));
            Assert.True(line.Contains("window=100", StringComparison.Ordinal));
            Assert.True(line.Contains("count=100", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerFrameStats.ResetForTests();
        }
    }

    [Fact]
    public void Bucket_ResetsOnEveryFlush_AndRollingWindowDoesNot()
    {
        ImpellerFrameStats.ResetForTests();
        ImpellerFrameStats.Enabled = true;
        ImpellerFrameStats.ReportPath = "";

        try
        {
            for (var i = 0; i < 4; i++) ImpellerFrameStats.Record(10, 4);
            var first = ImpellerFrameStats.Flush()!;
            Assert.True(first.Contains("bucketFrames=4", StringComparison.Ordinal));

            // Nothing recorded between flushes → the bucket is empty, but the
            // rolling window still describes the previous four frames. That
            // asymmetry is what lets a harness read "this 5 s window had no
            // frames" without losing the frame-cost history.
            var second = ImpellerFrameStats.Flush()!;
            Assert.True(second.Contains("bucketFrames=0", StringComparison.Ordinal));
            Assert.True(second.Contains("window=4", StringComparison.Ordinal));
            Assert.True(second.Contains("count=4", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerFrameStats.ResetForTests();
        }
    }

    [Fact]
    public void Window_KeepsAtMostWindowSizeSamples_AndTracksLifetimeCounts()
    {
        ImpellerFrameStats.ResetForTests();
        ImpellerFrameStats.Enabled = true;
        ImpellerFrameStats.ReportPath = "";

        try
        {
            var n = ImpellerFrameStats.WindowSize + 25;
            for (var i = 0; i < n; i++) ImpellerFrameStats.Record(2, 1);

            var (frames, totalMs, presentMs) = ImpellerFrameStats.Snapshot();
            Assert.Equal(n, frames);
            Assert.Equal(n * 2.0, totalMs, 3);
            Assert.Equal(n * 1.0, presentMs, 3);

            var line = ImpellerFrameStats.Flush()!;
            Assert.True(line.Contains($"window={ImpellerFrameStats.WindowSize}", StringComparison.Ordinal));
            Assert.True(line.Contains($"count={n}", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerFrameStats.ResetForTests();
        }
    }

    [Fact]
    public void Flush_WritesTheDocumentedLineShapeToTheReportFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dashstudio-perf-tests",
            Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "frame-stats.log");
        ImpellerFrameStats.ResetForTests();
        ImpellerFrameStats.Enabled = true;
        ImpellerFrameStats.ReportPath = path;

        try
        {
            ImpellerFrameStats.Record(12.5, 6.25);
            var line = ImpellerFrameStats.Flush();
            Assert.NotNull(line);

            Assert.True(File.Exists(path), "flush must create the report file (and its directory)");
            var written = File.ReadAllText(path);
            Assert.True(written.Contains("frame-stats count=1", StringComparison.Ordinal));

            // The fields tools/perf_impeller_vs_skia.ps1 parses. A rename here
            // is a silent harness break, so the names are pinned literally.
            foreach (var field in new[]
                     {
                         "count=", "window=", "avg=", "p50=", "p95=", "max=",
                         "presentAvg=", "lifetimeAvg=", "bucketFrames=",
                         "bucketAvg=", "bucketP95=", "bucketMax=",
                     })
                Assert.True(line.Contains(field, StringComparison.Ordinal));

            // Values are invariant-culture decimals with two places + "ms" so a
            // cp936 host cannot produce a comma decimal separator the parser
            // would split on.
            Assert.Matches(@"avg=\d+\.\d{2}ms", line);
        }
        finally
        {
            ImpellerFrameStats.ResetForTests();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Disabled_RecordsNothing()
    {
        ImpellerFrameStats.ResetForTests();
        ImpellerFrameStats.Enabled = false;
        ImpellerFrameStats.ReportPath = "";

        try
        {
            ImpellerFrameStats.EndFrame(ImpellerFrameStats.BeginFrame());
            var (frames, _, _) = ImpellerFrameStats.Snapshot();
            Assert.Equal(0, frames);
            Assert.Null(ImpellerFrameStats.Flush());
        }
        finally
        {
            ImpellerFrameStats.ResetForTests();
        }
    }
}
