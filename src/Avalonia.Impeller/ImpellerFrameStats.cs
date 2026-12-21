using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Avalonia.Impeller;

/// <summary>Per-frame wall-clock accounting for the Impeller window path —
/// a **read-only diagnostic** (2026-11-19 perf batch). Nothing here changes
/// what is drawn, when it is drawn, or how long any step takes beyond the
/// cost of two <see cref="Stopwatch.GetTimestamp"/> calls per frame (tens of
/// nanoseconds; measured against the 8-20 ms frames this reports).
///
/// <para><b>Why it exists.</b> The renderer smoke hook records
/// <c>firstFrameMs</c> — one number for the whole startup. Answering "is the
/// Impeller backend slow at steady state, or was that startup only?" needs
/// the distribution of per-frame cost, and the honest split between the
/// <i>recording</i> half (Avalonia calling into the drawing context: geometry
/// mapping, paint mapping, display-list construction) and the
/// <i>presentation</i> half (impeller <c>DrawDisplayList</c> + swap). Both are
/// sampled here; see <see cref="FrameSample"/>.</para>
///
/// <para><b>Enabling.</b> Off by default: <c>DASHSTUDIO_PERF_STATS=1</c> or
/// the existing <c>DASHSTUDIO_RENDERER_SMOKE=1</c> turns it on, so every
/// renderer smoke run produces frame data as a side effect. The report file
/// comes from <c>DASHSTUDIO_PERF_STATS_PATH</c>; without it the library writes
/// <c>%LOCALAPPDATA%/Avalonia.Impeller/frame-stats.log</c> (same root as the
/// probe cache, and the library never reaches into DashStudio's log tree —
/// it is a shareable standalone library).</para>
///
/// <para><b>Cost of a disabled sampler.</b> <see cref="Enabled"/> is resolved
/// once, on the first <see cref="BeginFrame"/> call, from the environment.
/// When off, <see cref="BeginFrame"/> returns a timestamp the caller never
/// uses in a branch that a JIT can fold, so a normal app pays ~one
/// <c>Stopwatch.GetTimestamp</c> per frame.</para>
/// </summary>
public static class ImpellerFrameStats
{
    /// <summary>How many recent frames the percentile window keeps. 600 at
    /// 60 fps is ten seconds — long enough to average out one slow workspace
    /// switch, short enough that the p95 describes the current scene rather
    /// than the startup burst.</summary>
    public const int WindowSize = 600;

    private const int FlushIntervalMs = 5000;

    private static readonly object Gate = new();
    private static readonly double[] Window = new double[WindowSize];
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static int _windowCount;
    private static int _windowNext;
    private static int? _enabled;
    private static Timer? _flushTimer;
    private static long _totalFrames;
    private static double _totalMs;
    private static double _totalPresentMs;
    private static string? _reportPath;
    private static bool _wroteFirstLine;

    // Since-last-flush bucket. The rolling window answers "what does a frame
    // cost right now"; the bucket answers "what did frames cost during the
    // five seconds that just ended" — which is what lets an external harness
    // attribute frames to a scene it switched into (the app's own scene
    // switching is not instrumented, and per-scene averages cannot come out
    // of a rolling window that spans scene boundaries).
    private static readonly List<double> Bucket = new(256);
    private static long _bucketFrames;
    private static double _bucketMs;
    private static double _bucketPresentMs;

    /// <summary>True when this process is collecting frame statistics.
    /// Resolved from <c>DASHSTUDIO_PERF_STATS</c> / <c>DASHSTUDIO_RENDERER_SMOKE</c>
    /// on first use; settable by tests to avoid the environment.</summary>
    public static bool Enabled
    {
        get
        {
            if (_enabled is { } v) return v != 0;
            var on = IsTruthy(Environment.GetEnvironmentVariable("DASHSTUDIO_PERF_STATS"))
                     || IsTruthy(Environment.GetEnvironmentVariable("DASHSTUDIO_RENDERER_SMOKE"));
            _enabled = on ? 1 : 0;
            return on;
        }
        set => _enabled = value ? 1 : 0;
    }

    /// <summary>Where the periodic <c>frame-stats</c> lines go. Null until
    /// resolved (first sample or an explicit <see cref="ReportPath"/> set).</summary>
    public static string? ReportPath
    {
        get
        {
            if (_reportPath is not null) return _reportPath;
            var explicitPath = Environment.GetEnvironmentVariable("DASHSTUDIO_PERF_STATS_PATH");
            if (!string.IsNullOrWhiteSpace(explicitPath))
                return _reportPath = explicitPath;
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
            return _reportPath = Path.Combine(root, "Avalonia.Impeller", "frame-stats.log");
        }
        set => _reportPath = value;
    }

    /// <summary>One frame's two measured halves, in milliseconds.</summary>
    /// <param name="TotalMs">From the compositor asking for a drawing context
    /// to the frame lease being disposed (i.e. after present returned). This
    /// is the number that matters for "can the backend keep up".</param>
    /// <param name="PresentMs">The presentation half only: the finished
    /// display list drawn into the frame surface plus swap. Subtracting this
    /// from <paramref name="TotalMs"/> leaves the recording half — Avalonia's
    /// drawing calls translated into display-list commands, which is the part
    /// that is <i>this</i> package's own code (as opposed to the impeller
    /// engine's rasterizer).</param>
    public readonly record struct FrameSample(double TotalMs, double PresentMs);

    /// <summary>Starts the clock for one frame. Cheap when disabled.</summary>
    public static long BeginFrame() => Stopwatch.GetTimestamp();

    /// <summary>Records one completed frame. <paramref name="startedAt"/> is
    /// the value <see cref="BeginFrame"/> returned; <paramref name="presentStartedAt"/>
    /// is the timestamp taken just before the display list is drawn (or 0 when
    /// the caller does not separate the halves). Never throws — a diagnostic
    /// must not become the failure it is measuring.</summary>
    public static void EndFrame(long startedAt, long presentStartedAt = 0)
    {
        if (!Enabled) return;
        try
        {
            var now = Stopwatch.GetTimestamp();
            var totalMs = ElapsedMs(startedAt, now);
            var presentMs = presentStartedAt == 0 ? 0 : ElapsedMs(presentStartedAt, now);
            Record(totalMs, presentMs);
        }
        catch
        {
            // Diagnostics are best effort.
        }
    }

    /// <summary>Adds one sample and, on the first sample, arms the periodic
    /// reporter. Public so tests can pin the percentile math and the file
    /// format without a GPU.</summary>
    public static void Record(double totalMs, double presentMs)
    {
        lock (Gate)
        {
            Window[_windowNext] = totalMs;
            _windowNext = (_windowNext + 1) % WindowSize;
            if (_windowCount < WindowSize) _windowCount++;
            _totalFrames++;
            _totalMs += totalMs;
            _totalPresentMs += presentMs;
            Bucket.Add(totalMs);
            _bucketFrames++;
            _bucketMs += totalMs;
            _bucketPresentMs += presentMs;

            if (_flushTimer is null)
            {
                ImpellerBackendDiagnostics.Note("frame-stats",
                    $"collecting (every {FlushIntervalMs}ms → {ReportPath})");
                _flushTimer = new Timer(static _ => Flush(), null, FlushIntervalMs, FlushIntervalMs);
            }
        }
    }

    /// <summary>Composes one <c>frame-stats</c> line from the current window
    /// and appends it to <see cref="ReportPath"/> (and to the in-memory probe
    /// log the first time, so a smoke run's main log points at the file).
    /// Returns the line, or null when nothing was sampled yet.
    /// <para>
    /// Each line carries BOTH views: the rolling window (p50/p95 over the last
    /// ≤600 frames — "what does a frame cost now") and the <c>bucket*</c>
    /// fields (the frames since the previous flush — "what did they cost
    /// during that five seconds"). The bucket is what an external harness uses
    /// to attribute frames to a scene: switch workspace, keep the flush
    /// interval in mind, and read the bucket that lands entirely inside the
    /// dwell.
    /// </para></summary>
    public static string? Flush()
    {
        string? line = null;
        try
        {
            double[] copy;
            double[] bucketCopy;
            int count;
            long frames;
            double totalMs, presentMs;
            lock (Gate)
            {
                count = _windowCount;
                if (count == 0) return null;
                copy = new double[count];
                for (var i = 0; i < count; i++)
                {
                    // Oldest-first order; the writer index is _windowNext.
                    var idx = (_windowNext - count + i + WindowSize * 2) % WindowSize;
                    copy[i] = Window[idx];
                }
                bucketCopy = Bucket.ToArray();
                Bucket.Clear();
                _bucketFrames = 0;
                _bucketMs = 0;
                _bucketPresentMs = 0;
                frames = _totalFrames;
                totalMs = _totalMs;
                presentMs = _totalPresentMs;
            }

            Array.Sort(copy);
            Array.Sort(bucketCopy);
            var avg = copy.Average();
            var p50 = Percentile(copy, 0.50);
            var p95 = Percentile(copy, 0.95);
            var max = copy[^1];
            var lifetimeAvg = frames == 0 ? 0 : totalMs / frames;
            var lifetimePresentAvg = frames == 0 ? 0 : presentMs / frames;

            var bucketFrames = bucketCopy.Length;
            var bucketAvg = bucketFrames == 0 ? 0 : bucketCopy.Average();
            var bucketP95 = bucketFrames == 0 ? 0 : Percentile(bucketCopy, 0.95);
            var bucketMax = bucketFrames == 0 ? 0 : bucketCopy[^1];

            line = string.Create(CultureInfo.InvariantCulture,
                $"frame-stats count={frames} window={count} avg={avg:F2}ms p50={p50:F2}ms p95={p95:F2}ms max={max:F2}ms presentAvg={lifetimePresentAvg:F2}ms lifetimeAvg={lifetimeAvg:F2}ms bucketFrames={bucketFrames} bucketAvg={bucketAvg:F2}ms bucketP95={bucketP95:F2}ms bucketMax={bucketMax:F2}ms");

            var path = ReportPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                // Robust（2026-11-21）：裸文件名（DASHSTUDIO_PERF_STATS_PATH=stats.log）
                // 的 GetDirectoryName 返回 ""——CreateDirectory("") 抛
                // ArgumentException，被外层 catch 吞掉，表现为"日志文件永远没写
                // 出来"的静默失败。目录为空时跳过创建，直接按相对路径写。
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }

            if (!_wroteFirstLine)
            {
                _wroteFirstLine = true;
                ImpellerBackendDiagnostics.Note("frame-stats", $"writing to {path}");
            }
        }
        catch
        {
            // Diagnostics are best effort (a read-only profile directory must
            // not break rendering).
        }
        return line;
    }

    /// <summary>Cumulative counters since process start, for tests and the
    /// perf harness: (frames, total ms, present ms).</summary>
    public static (long Frames, double TotalMs, double PresentMs) Snapshot()
    {
        lock (Gate) return (_totalFrames, _totalMs, _totalPresentMs);
    }

    /// <summary>Test seam: clears samples and the reporter so one test cannot
    /// leak a timer or a window into the next.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Array.Clear(Window);
            _windowCount = 0;
            _windowNext = 0;
            _totalFrames = 0;
            _totalMs = 0;
            _totalPresentMs = 0;
            Bucket.Clear();
            _bucketFrames = 0;
            _bucketMs = 0;
            _bucketPresentMs = 0;
            _enabled = null;
            _wroteFirstLine = false;
            _flushTimer?.Dispose();
            _flushTimer = null;
        }
    }

    /// <summary>Nearest-rank percentile over an already-sorted array.</summary>
    private static double Percentile(double[] sorted, double q)
    {
        if (sorted.Length == 0) return 0;
        var rank = (int)Math.Ceiling(q * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }

    private static double ElapsedMs(long from, long to) =>
        (to - from) * 1000.0 / Stopwatch.Frequency;

    private static bool IsTruthy(string? value) =>
        value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));
}
