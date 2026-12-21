using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.OpenGL;
using NImpeller;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// 离屏渲染 + 真回读（R5 车道，2026-11-18）。
//
// 背景：NImpeller 3.50.0.1 的 C SDK 没有 ReadPixels，ImpellerContext 也没有
// MakeCurrent / share-group（nimpeller-members.txt 实证）。但"没有回读原语"并
// 不等于"离屏不可实现"——缺的只是 Impeller 侧的入口，GL 侧的东西都在：
//
//   * Impeller 的 GLES 后端**用调用线程当前的 GL 上下文**做渲染：
//     CreateOpenGLESNew(GetProcAddress) 拿到的只是函数表，实际执行落在当前
//     上下文的 GL 上（窗口路径正是这么把 DL 画进宿主 FBO 的）。
//   * 所以只要**自己建一个 EGL 上下文 + 自己建一个 FBO**，用
//     SurfaceCreateWrappedFBONew 把 DL 画进去，再对这个 FBO 调 glReadPixels，
//     就拿到真实像素。深探 ImpellerGlProbe.Run() 已经把这条链路（EGL→Impeller
//     GLES→wrapped FBO→draw→present）在真机上跑通过，这里只是把 FBO 换成自建
//     的纹理、把 present 换成 glReadPixels。
//
// 为什么自建上下文而不是借窗口的：
//   * 窗口 context 是渲染线程的（GLES 线程亲和，impeller.h）；从 UI 线程
//     MakeCurrent 会打架。
//   * 离屏读回不该要求"先有一个窗口"——Skia 的 RenderTargetBitmap 也不需要。
//   * 深探（selector）已经证明这台机器上"EGL 显示 → 上下文 → Impeller GLES"可
//     用；不可用时我们诚实报错，不返回黑图。
//
// 线程模型：进程级单例，静态锁串行（EGL 上下文同一时刻只能 current 在一个
// 线程上）。刻意不 Dispose（进程生命周期）——GLES 上下文跨线程回收是 UB，
// 与 ImpellerWindowSurface 的"策略性泄漏 + 诊断"同一政策。
//
// 行序：glReadPixels 给的是 GL 自底向上的一行行（y=0 = 帧缓冲底行），而
// Avalonia 的 ILockedFramebuffer 是顶行优先。行翻转是纯 CPU 的一步
// （ImpellerReadbackRows），有测试；GL 那一半无法在 headless CI 验证，见
// 报告里的"未验证"栏。
//
// D-1（2026-11-20，车道 D）：PBO 异步回读。基线分解（fix-queue/
// impeller-vs-skia-perf.md：1280×800 录制 0.002 / GPU 0.015 / 回读 2.894 ms）
// 里同步 glReadPixels-进-客户端内存 占离屏成本 99.5%——那条调用在驱动里
// 是一次硬同步（管线 flush + 中转拷贝 + 上锁等待）。PBO 路径把 glReadPixels
// 变成**入队命令**（DMA 直读帧缓冲进 GPU 侧 buffer），CPU 侧只等 fence：
//   render+present → glBindBuffer(PIXEL_PACK) → glBufferData(NULL, STREAM_READ)
//   → glReadPixels(..., offset=0)（写进 PBO）→ glFenceSync
//   → [可插入任意 CPU 工作] → glClientWaitSync(1ms 轮询，驱动内阻塞、线程
//   间 Yield) → glMapBufferRange(READ) → Marshal.Copy → 翻转。
// 单帧收益 = 去掉客户端内存读回的强制 flush 与中转拷贝；批量收益 = 双 PBO
// 轮换（TryBeginReadback/CompleteReadback 分离）让第 N+1 帧的 GPU 光栅与
// 第 N 帧的 map+翻转重叠——任务书预期 5-10× 的来源。GL 命令流按序执行，
// 单 FBO 复用下轮换仍逐字节正确（readpixels-N 在光栅-N+1 之前被 GPU 执行）。
// 兼容缝：任一 ES3 函数解析不到（ES2 上下文）→ **能力探测失败回落原同步
// 路径**（不是 try-catch 吞错），像素正确性优先于速度。
// ============================================================================

/// <summary>纯 CPU 的行序转换（glReadPixels 自底向上 → Avalonia 顶行优先）。
/// 独立成 public 以便不碰 GPU 就能钉住这条最容易错、也最难在真机上发现的约定。
/// </summary>
public static class ImpellerReadbackRows
{
    /// <summary>
    /// 把 <paramref name="bottomUp"/>（高度 <paramref name="height"/>、行距
    /// <paramref name="sourceStride"/>）翻成顶行优先写进
    /// <paramref name="topDown"/>（行距 <paramref name="destinationStride"/>）。
    /// 两行距相等时是原地翻转的镜像拷贝；不等时逐行拷贝对应行区间。
    /// </summary>
    public static void FlipBottomUpToTopDown(
        byte[] bottomUp,
        int sourceStride,
        byte[] topDown,
        int destinationStride,
        int width,
        int height,
        int bytesPerPixel = 4)
    {
        ArgumentNullException.ThrowIfNull(bottomUp);
        ArgumentNullException.ThrowIfNull(topDown);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "尺寸必须为正");
        if (bytesPerPixel <= 0) throw new ArgumentOutOfRangeException(nameof(bytesPerPixel));
        var rowBytes = width * bytesPerPixel;
        if (sourceStride < rowBytes) throw new ArgumentOutOfRangeException(nameof(sourceStride));
        if (destinationStride < rowBytes) throw new ArgumentOutOfRangeException(nameof(destinationStride));
        if (bottomUp.Length < checked((height - 1) * (long)sourceStride + rowBytes))
            throw new ArgumentException("源缓冲不足以容纳 height 行", nameof(bottomUp));
        if (topDown.Length < checked((height - 1) * (long)destinationStride + rowBytes))
            throw new ArgumentException("目标缓冲不足以容纳 height 行", nameof(topDown));

        for (var row = 0; row < height; row++)
        {
            var src = checked((height - 1 - row) * sourceStride);
            var dst = checked(row * destinationStride);
            Buffer.BlockCopy(bottomUp, src, topDown, dst, rowBytes);
        }
    }
}

/// <summary>
/// I34（2026-12-15，车道 I34）离屏读回开关：环境变量
/// <c>DASHSTUDIO_IMPELLER_OFFSCREEN_READBACK</c> 只决定
/// <see cref="ImpellerOffscreenRenderer.TryRender"/> 是否执行 glReadPixels +
/// 行序翻转。缺省（变量缺失/空/**一切无法识别的值**，含 "1"/"true"）= 读回
/// ——与 2026-11-18 以来的生产行为逐字节一致（零行为变化）。显式
/// "0"/"false"（不区分大小写）= 诊断/基准模式：DL → wrapped-FBO → present
/// 照常跑（GPU 成本不变），但 <b>destination 缓冲不填充、像素未定义</b>——
/// 真像素消费方（RTB/Layer 的 Save/Lock/DrawBitmap）会被点名拒绝而不是拿到
/// 全零缓冲冒充成功（本文件"绝不黑图"纪律）。与 DirtyRectSwitch 同款解析
/// 纪律：无法识别的值按"未配置"处理，绝不静默改语义。
/// <see cref="ImpellerOffscreenRenderer.TryBeginReadback"/>（D-1 预取票据缝，
/// 生产未接线、benchmark/test-only）不受本开关影响——票据契约本就是
/// "Complete 后给真像素"。解析核心 <see cref="EnabledForValue"/> 是纯函数
/// （<see cref="ImpellerReadbackRows"/> 先例：不碰 GPU 就能钉住的约定）；
/// 开关状态经 ImpellerBackendDiagnostics 进 ProbeLog（首次 TryRender 一次）。
/// </summary>
public static class ImpellerOffscreenReadbackSwitch
{
    /// <summary>环境变量名（诊断行与测试共用同一事实源）。</summary>
    public const string EnvVar = "DASHSTUDIO_IMPELLER_OFFSCREEN_READBACK";

    private static bool? _overrideForTests;

    /// <summary>当前开关状态（TryRender 的路由判据，逐次读取）：true = 读回
    /// （生产语义）；false = 诊断模式（像素未定义）。测试缝优先于环境。</summary>
    public static bool ReadbackEnabled => _overrideForTests ?? EnabledForValue(
        Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>I34 纯决策核心：缺失/空 = 读回（缺省=1 现状）；"0"/"false"
    /// （不区分大小写）= 跳过读回；其余任何值（含 "1"/"true"/乱码）= 读回——
    /// 无法识别的值是"未配置"，不是"要求关闭"。</summary>
    public static bool EnabledForValue(string? value) =>
        string.IsNullOrEmpty(value) ||
        !(value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase));

    /// <summary>钉住开关的测试缝（null = 回落环境）。仅测试调用——进程级生效。</summary>
    public static void OverrideForTests(bool? value) => _overrideForTests = value;

    /// <summary>=0（诊断模式）的一次性 ProbeLog 行（Note 的 result 半边，
    /// topic 是 <c>offscreen-readback</c>）：点名环境变量、明说像素未定义，
    /// 主会话真机 grep <c>offscreen-readback:</c> 即可核对开关是否生效。</summary>
    public static string DisabledNote =>
        $"{EnvVar}=0 → TryRender skips glReadPixels + row flip (diagnostic: DL→FBO→present still " +
        "runs; destination pixels UNDEFINED — real-pixel consumers get a named refusal, " +
        "benchmark via TryRenderWithoutReadback)";

    /// <summary>缺省/开启状态的一次性 ProbeLog 行（读回开关状态进 ProbeLog 的
    /// 另一半：日志上能看出"这台机器读回还在"）。<paramref name="rawValue"/>
    /// 为 null 时记作 unset。</summary>
    public static string EnabledNote(string? rawValue) =>
        $"{EnvVar}={(rawValue ?? "unset")} → readback retained " +
        "(default semantics; production pixels unchanged)";

    /// <summary>=0 时像素消费方（RTB/Layer 的 Save/Lock/DrawBitmap）的点名义
    /// ——真像素拿不到就点名拒绝，绝不返回全零缓冲冒充成功。</summary>
    public static string ConsumerDisabledMessage(string member) =>
        "Avalonia.Impeller：离屏位图的 " + member + " 不可用——" + EnvVar +
        "=0（I34 诊断模式：离屏渲染照常跑，但 glReadPixels 与行序翻转被跳过，" +
        "真像素消费方拿不到图）。需要真像素请保持变量缺省或设 1；" +
        "基准/诊断请直接调 ImpellerOffscreenRenderer.TryRenderWithoutReadback。";
}

/// <summary>
/// 进程级离屏渲染器：自建 EGL 上下文 + 自建 FBO + Impeller GLES context，
/// 把一条 <see cref="ImpellerDisplayList"/> 画进 RGBA8 纹理并
/// <c>glReadPixels</c> 回读。仅由 <see cref="ImpellerRenderTargetBitmapImpl"/>
/// 的 Save/Lock 使用（那是 Avalonia 唯一要求"离屏真像素"的契约面）。
/// </summary>
internal static class ImpellerOffscreenRenderer
{
    // GL 常量（ES2/GL2 通用子集，与 Canvas3D 批次同一套字面量）。
    private const int GlTexture2D = 0x0DE1;
    private const int GlRgba = 0x1908;
    private const int GlUnsignedByte = 0x1401;
    private const int GlRgba8 = 0x8058;
    private const int GlTextureMinFilter = 0x2801;
    private const int GlTextureMagFilter = 0x2800;
    private const int GlNearest = 0x2600;
    private const int GlTextureWrapS = 0x2802;
    private const int GlTextureWrapT = 0x2803;
    private const int GlClampToEdge = 0x812F;
    private const int GlFramebuffer = 0x8D40;
    private const int GlColorAttachment0 = 0x8CE0;
    private const int GlFramebufferComplete = 0x8CD5;

    /// <summary>GL_FRAMEBUFFER_BINDING（与 ImpellerWindowSurface 同一字面量）。</summary>
    private const int GlFramebufferBinding = 0x8CA6;

    /// <summary>[L404] GL_NO_ERROR。glGetError 返回它 = 错误队列已空。</summary>
    private const int GlNoError = 0;

    /// <summary>[L404] 排空陈旧 GL 错误的读取上限：glGetError 每读一次清一个
    /// 标志，正常驱动最多几步就归零；坏驱动若无限报错也不能把渲染线程卡死。</summary>
    private const int GlErrorDrainCap = 16;

    // ---- D-1：PBO 回读的 GL 常量（GLES3 / GL3.0 核心，不带后缀名） ----
    private const int GlPixelPackBuffer = 0x88EB;
    private const int GlStreamRead = 0x88E5;
    private const int GlMapReadBit = 0x0001;
    private const int GlSyncGpuCommandsComplete = 0x9112;
    private const int GlSyncFlushCommandsBit = 0x00000001;
    private const int GlAlreadySignaled = 0x911A;
    private const int GlTimeoutExpired = 0x911B;
    private const int GlConditionSatisfied = 0x911C;
    private const int GlWaitFailed = 0x911D;

    /// <summary>fence 轮询的单片等待（glClientWaitSync 的 timeout 参数）：
    /// 1ms——驱动内阻塞等待（不是自旋），出调用后 Thread.Yield 让核。</summary>
    private const ulong FencePollSliceNanoseconds = 1_000_000;

    /// <summary>轮询片数上限（≈2s）：超过后改为**长等待**（fence 按 GL 规范
    /// 必然 signaled），与旧同步路径的"终会返回"语义一致——绝不带着未完成的
    /// DMA 假装成功。软件光栅（llvmpipe）大帧可能慢，2s 只是让出"礼貌期"。</summary>
    private const int FencePollMaxSlices = 2_000;

    /// <summary>Robust（2026-11-21）：fence 等待的**硬上限**（≈60s @ 1ms/片）。
    /// 基线在 2s 礼貌期后无限等待——正常机器上 fence 必然 signaled，但设备
    /// 丢失/驱动重置（TDR、外接显卡拔出、VM 快照恢复）恰恰是"fence 永远不
    /// signaled"的现实来源，无限等待 = 调用线程（通常是 UI 线程的
    /// RenderTargetBitmap.Save/Lock）永久挂死——正是本车道要消灭的静默故障。
    /// 60s 远超软件光栅的最坏合理值（回读基线 2.9ms，llvmpipe 放大百倍也只
    /// 300ms 量级）；到点抛 <see cref="InvalidOperationException"/>，由
    /// TryRender/TryBeginReadback 的 catch 转成点名 reason 上抛，绝不拿未完成
    /// DMA 冒充像素。internal 供 Robust 测试钉住上限算术。</summary>
    internal const int FenceHardCapSlices = 60_000;

    /// <summary>L223：礼貌期之后的"长等待"单片时长（1s）——**有界**调用。
    /// 旧实现传 <c>ulong.MaxValue</c>（GL_TIMEOUT_INFINITE）：驱动在设备丢失时
    /// 永不返回，循环根本数不到下一片，<see cref="FenceHardCapSlices"/> 的
    /// 60s 上限名存实亡（无限阻塞）。1s 片保留"不再 1ms 一次地烧核"的本意，
    /// 又让硬帽最迟 1 秒后可达。</summary>
    private const ulong FenceLongWaitNanoseconds = 1_000_000_000UL;

    /// <summary>硬帽的墙钟口径（与 60000 片 × 1ms 同值 60s）。长等待阶段每片
    /// 最长 1s，片数不再是时间上界，所以两道判据（片数 + 墙钟）并用。
    /// static readonly 而不是 const：算式引用 ulong 常量，交给运行期折叠。</summary>
    private static readonly double FenceHardCapSeconds =
        FenceHardCapSlices * (FencePollSliceNanoseconds / 1e9);

    /// <summary>回读尺寸上限（防御性：单张 RTB 不该拿掉几百 MB）。</summary>
    public const int MaxPixels = 16 * 1024 * 1024;

    internal delegate void ReadPixelsDel(int x, int y, int width, int height, int format, int type, IntPtr data);

    /// <summary>[L404] glGetError 入口（诊断用；返回 0 = GL_NO_ERROR）。</summary>
    internal delegate int GetErrorDel();

    // PBO/fence 族经 GetProcAddress 解析（与 ReadPixelsDel 同款模式——GlInterface
    // 的生成面没有这些成员的稳定保证，ES2 上下文上它们本来就不存在）。
    internal delegate void GenBuffersDel(int n, out int buffers);
    internal delegate void DeleteBuffersDel(int n, ref int buffers);
    internal delegate void BindBufferDel(int target, int buffer);
    internal delegate void BufferDataDel(int target, IntPtr size, IntPtr data, int usage);
    internal delegate IntPtr MapBufferRangeDel(int target, IntPtr offset, IntPtr length, int access);
    internal delegate byte UnmapBufferDel(int target);
    internal delegate IntPtr FenceSyncDel(int condition, int flags);
    internal delegate int ClientWaitSyncDel(IntPtr sync, int flags, ulong timeoutNanoseconds);
    internal delegate void DeleteSyncDel(IntPtr sync);

    private static readonly object Gate = new();
    private static OffscreenState? _state;

    /// <summary>[L404] Present 的 int 返回码按本仓约定解释：<b>0 = 失败、非零 =
    /// 成功</b>（与 <see cref="Avalonia.Impeller.ImpellerRenderBackendSelector"/>、
    /// <c>Platform/ImpellerVulkanProbe.cs</c> 的 <c>Present() != 0</c> 以及
    /// <see cref="IImpellerFrame.PresentSucceeded"/> 的文档同一口径）。纯函数，
    /// headless 可测；GL 那一半只能真机证。</summary>
    internal static bool IsPresentSuccess(int presentResult) => presentResult != 0;

    /// <summary>[L404] glUnmapBuffer 的 GLboolean 返回：<b>0 = GL_FALSE</b>
    /// （映射期间缓冲内容失效）、非零 = GL_TRUE。纯函数，headless 可测。</summary>
    internal static bool IsUnmapSuccess(byte unmapResult) => unmapResult != 0;

    /// <summary>失败路径守卫（L152 2026-12-17）：离屏上下文丢失后的**有界重探**
    /// 账本。_state 建成后若上下文真的丢失（驱动重置、设备拔出、VM 快照恢复），
    /// 旧行为只会逐次失败并报因，永远不重建；这里允许最多
    /// <see cref="ContextReprobeLedger.MaxAttempts"/> 次重建，连续失败超过上限即
    /// 标记放弃（不无限重试），之后 EnsureState 直接报同一条原因、不再碰 EGL。
    /// 一次成功渲染清零计数。只在 <see cref="Gate"/> 内触达。</summary>
    private static readonly ContextReprobeLedger Reprobe = new();

    /// <summary>D-2/D-1 测试缝：已完成的回读次数（同步直读与 PBO complete 各计
    /// 一次）。Interlocked 维护：断言方可能不在 Gate 上。</summary>
    internal static long ReadbackOps;

    /// <summary>D-1 测试缝：true 时强制走同步直读路径（像素正确性对照用）；
    /// null = 自动（有能力就走 PBO）。</summary>
    internal static bool? ForceSyncReadbackForTests;

    private sealed class OffscreenState
    {
        public required Avalonia.OpenGL.Egl.EglDisplay Display { get; init; }
        public required IGlContext Gl { get; init; }
        public required ImpellerContext Impeller { get; init; }
        public int Fbo { get; set; } = -1;
        public int Texture { get; set; } = -1;
        public int FboWidth { get; set; }
        public int FboHeight { get; set; }
        public ReadPixelsDel? ReadPixels { get; set; }

        /// <summary>[L404] glGetError 入口缓存（诊断用；null = 解析不到，放弃诊断）。
        /// 与 <see cref="ReadPixels"/> 同款 GetProcAddress 解析。</summary>
        public GetErrorDel? GetError { get; set; }

        /// <summary>D-1：PBO 能力面（一次探测，全有或全无）。null = 本上下文
        /// 没有 ES3 PBO/fence 族 → 同步路径。</summary>
        public PboSupport? Pbo { get; set; }

        /// <summary>能力探测失败的原因（记住失败，避免每帧重复 GetProcAddress）。</summary>
        public string? PboUnsupportedReason { get; set; }

        /// <summary>fix-2（2026-11-22）：栅栏能力的实测结果（缓存——一次探测，
        /// 与 Pbo 同款全有或全无）。null = 尚未探测。</summary>
        public FenceProbeResult? Fence { get; set; }
    }

    /// <summary>失败路径守卫（L152 2026-12-17）：离屏上下文失败的有界重探账本
    /// ——纯逻辑、零 GL，可 headless 测试。语义：每次失败 <see cref="OnFailure"/>
    /// 计数，前 <see cref="MaxAttempts"/> 次允许释放旧状态重探；再失败即
    /// <see cref="IsGaveUp"/> 为真并保留 <see cref="GaveUpReason"/>（不无限重试）。
    /// <see cref="OnSuccess"/> 只在尚未放弃时清零（放弃是终局）。</summary>
    internal sealed class ContextReprobeLedger
    {
        /// <summary>允许重建离屏上下文的最大次数（之后标记放弃）。2 = 一次真的
        /// 丢失会被重建一次；重建出来的上下文再失败就说明是持续故障，不值得
        /// 每次调用都重建（重建本身有成本、还会泄漏失败路径的 EGL 资源）。</summary>
        public const int MaxAttempts = 2;

        private int _attempts;
        private string? _gaveUpReason;

        /// <summary>自上次成功以来记下的失败数（诊断）。</summary>
        public int Attempts => _attempts;

        /// <summary>非 null = 已放弃重探；EnsureState 直接以它报因。</summary>
        public string? GaveUpReason => _gaveUpReason;

        public bool IsGaveUp => _gaveUpReason is not null;

        /// <summary>记一次失败。true = 还在上限内，调用方释放旧状态后可以重探；
        /// false = 已达上限并标记放弃，调用方同样释放旧状态但此后不再重建。</summary>
        public bool OnFailure(string reason)
        {
            _attempts++;
            if (_attempts > MaxAttempts)
            {
                // 放弃是终局：理由只写一次（后续失败不再翻案，2026-12-20 门禁用例
                // FailureConvergenceTests 钉住；此前每次失败都重写，诊断读到的是
                // "最后一次"而不是触发放弃的那一次）。
                _gaveUpReason ??=
                    $"离屏上下文连续失败 {_attempts} 次，已达重探上限 {MaxAttempts}，放弃重建" +
                    $"（最后一次原因：{reason}）";
                return false;
            }

            return true;
        }

        /// <summary>一次成功渲染：清零失败计数。放弃是终局，不因它清零。</summary>
        public void OnSuccess()
        {
            if (_gaveUpReason is null)
                _attempts = 0;
        }

        /// <summary>完全复位（测试隔离；生产路径不调用）。</summary>
        public void Reset()
        {
            _attempts = 0;
            _gaveUpReason = null;
        }

        /// <summary>测试：直接摆出历史状态（模拟已耗尽/未耗尽的重探），
        /// 让 EnsureState 的拒绝分支不碰 EGL 也能被钉住。</summary>
        internal void Seed(int attempts, string? gaveUpReason)
        {
            _attempts = Math.Max(0, attempts);
            _gaveUpReason = gaveUpReason;
        }
    }

    /// <summary>fix-2（2026-11-22）：栅栏能力的实测结论。符号存在（ResolvePbo
    /// 全绿）不等于栅栏可用——ANGLE 可能解析到 glFenceSync 符号而调用返回 NULL
    ///（2026-11-22 本机实证，此前正常）。[L29 2026-11-23 / lane-queue L13-F3]
    /// 产品路径对 fence 不可用**降级为同步直读**（EnqueueReadback 记一次诊断后
    /// 返回 null，调用方走既有同步路径——像素正确性优先于速度，与文件头"任一
    /// ES3 函数解析不到 → 回落同步路径"的兼容缝设计意图一致，补上"fence 建不
    /// 起来"这一种退化）；本探测同时供测试 skip 门诚实跳过。</summary>
    private sealed class FenceProbeResult
    {
        public required bool Available { get; init; }
        public required string Reason { get; init; }
    }

    /// <summary>栅栏（glFenceSync）能力探测：真实调用一次 glFenceSync，非 NULL
    /// 即可用（随后立即 DeleteSync，不污染任何 GL 状态）。结果按离屏上下文缓存。
    /// internal 供测试 skip 门——依赖 PBO/fence 的测试据此诚实 Skip，而不是把
    /// 环境能力退化冒充产品回归。上下文不可用（无 EGL 等）同样 false + 原因。</summary>
    internal static bool FenceSyncAvailable(out string reason)
    {
        lock (Gate)
        {
            var state = EnsureState(out var ensureReason);
            if (state is null)
            {
                reason = ensureReason;
                return false;
            }

            if (state.Fence is { } cached)
            {
                reason = cached.Reason;
                return cached.Available;
            }

            try
            {
                using (state.Gl.MakeCurrent())
                {
                    var pbo = ResolvePbo(state, state.Gl);
                    if (pbo is null)
                    {
                        state.Fence = new FenceProbeResult
                        {
                            Available = false,
                            Reason = state.PboUnsupportedReason ?? "ES3 PBO/fence 族不完整",
                        };
                    }
                    else
                    {
                        var fence = pbo.FenceSync(GlSyncGpuCommandsComplete, 0);
                        state.Fence = fence != IntPtr.Zero
                            ? new FenceProbeResult { Available = true, Reason = "" }
                            : new FenceProbeResult
                            {
                                Available = false,
                                Reason = "glFenceSync 返回 NULL（本机 GL/ANGLE 不提供可用的栅栏）",
                            };
                        if (fence != IntPtr.Zero)
                        {
                            try { pbo.DeleteSync(fence); } catch { /* 防御性：栅栏已被驱动回收时删除失败无动作 */ }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                state.Fence = new FenceProbeResult
                {
                    Available = false,
                    Reason = $"{ex.GetType().Name}: {ex.Message}",
                };
            }

            reason = state.Fence.Reason;
            return state.Fence.Available;
        }
    }

    /// <summary>一次探测出的 PBO/fence 函数表 + 双 buffer 轮换状态。所有成员
    /// 只在 Gate 内触达（离屏渲染器本就全串行）。internal 只是签名可见性
    /// （票据字段引用它）；构造只发生在 <see cref="ResolvePbo"/> 的能力探测。</summary>
    internal sealed class PboSupport
    {
        public required GenBuffersDel GenBuffers { get; init; }
        public required DeleteBuffersDel DeleteBuffers { get; init; }
        public required BindBufferDel BindBuffer { get; init; }
        public required BufferDataDel BufferData { get; init; }
        public required MapBufferRangeDel MapBufferRange { get; init; }
        public required UnmapBufferDel UnmapBuffer { get; init; }
        public required FenceSyncDel FenceSync { get; init; }
        public required ClientWaitSyncDel ClientWaitSync { get; init; }
        public required DeleteSyncDel DeleteSync { get; init; }
        public required ReadPixelsDel ReadPixels { get; init; }

        /// <summary>双 PBO 轮换（0/1）。每个槽位最多挂一张未完成票据；复用槽位
        /// 前先兑现旧票据（GL 流水线按序，旧 DMA 几乎必然已完成）。</summary>
        public readonly int[] Buffers = new int[2];
        public readonly ImpellerReadbackTicket?[] Outstanding = new ImpellerReadbackTicket?[2];
        public int NextSlot;

        /// <summary>GenBuffers 一次性建出的两个 buffer 名字（槽位 0/1）。</summary>
        public bool Created;
    }

    /// <summary>一张进行中的异步回读票据：Begin 时已渲染并把 DMA 入队，
    /// Complete 前 CPU 可以做任何别的事。线程安全（Complete 自己拿 Gate +
    /// MakeCurrent）；单张票据不可并发 Complete。显示列表归调用方（与
    /// <see cref="TryRender"/> 同一所有权契约——票据不碰它的寿命）。</summary>
    public sealed class ImpellerReadbackTicket : IDisposable
    {
        internal required PboSupport? Pbo;
        internal required int Slot;
        internal required int Buffer;
        internal required IntPtr Fence;
        internal required byte[] Destination;
        internal required int Width;
        internal required int Height;
        internal bool Completed;

        /// <summary>Robust（2026-11-21）：CompleteTicket 曾抛异常（fence 超硬帽、
        /// map 失败、WAIT_FAILED）。Completed 仍会在 finally 置真（防重入），但
        /// "已完成的票据幂等成功"只对**成功**的完成成立——失败完成的票据若再被
        /// CompleteReadback 判成 true，调用方（RTB 的像素缓存路径）会把从未填充
        /// 的 Destination 当成像素上抛：一张全零的黑图冒充渲染结果。此标志由
        /// CompleteTicket 的 catch 置位。</summary>
        internal bool Failed;

        /// <summary>L291：票据未完成就被 Dispose（放弃，见 <see cref="Dispose"/>）。
        /// Destination 从未填充，CompleteReadback 必须拒绝它——否则"放弃"与
        /// "成功完成"在调用方眼里无法区分（全零缓冲冒充像素，与 Failed 同一
        /// 黑图形状）。</summary>
        internal bool Abandoned;

        /// <summary>放弃这张票据：删 fence（GL 允许删除未 signaled 的 sync 对象）
        /// 并解除槽位登记。Destination 里的内容是**未定义的**——放弃即不读。</summary>
        public void Dispose()
        {
            lock (Gate)
            {
                if (Completed) return;
                Completed = true;
                // L291：未完成即放弃。Destination 从未填充，CompleteReadback
                // 必须据此拒绝（"已完成"不等于"成功完成"）。
                Abandoned = true;
                try { Pbo.DeleteSync(Fence); } catch { /* 防御性：GL 上下文已失活/栅栏已回收时删除失败无动作 */ }
                if (ReferenceEquals(Pbo.Outstanding[Slot], this))
                    Pbo.Outstanding[Slot] = null;
            }
        }
    }

    /// <summary>当前回读模式（诊断/测试）："none"（无 EGL）/ "pbo" /
    /// "sync"（无 ES3 PBO 族）/ "sync (fence-degraded)"（PBO 符号在但栅栏
    /// 运行期建不起来——L13-F3 降级后每帧同步直读）。</summary>
    internal static string ReadbackMode
    {
        get
        {
            lock (Gate)
            {
                if (_state is null)
                    return "none";
                if (_state.Pbo is null)
                    return "sync";
                return _state.Fence is { Available: false } ? "sync (fence-degraded)" : "pbo";
            }
        }
    }

    /// <summary>[L29 2026-11-23] 测试接缝：强制栅栏探测结论（null = 清除覆盖，
    /// 恢复真实探测/重新允许 PBO）。只改**已存在**离屏状态的 Fence 缓存——
    /// 状态未建时无操作（先调 <see cref="IsAvailable"/> 建状态）。钉 L13-F3
    /// 降级路径的确定性用（fence 健康的机器上也能把状态摆成"栅栏不可用"）。</summary>
    internal static void OverrideFenceProbeForTests(bool? available, string reason = "test-override")
    {
        lock (Gate)
        {
            if (_state is null)
                return;
            _state.Fence = available is { } a
                ? new FenceProbeResult { Available = a, Reason = reason }
                : null;
        }
    }

    private static string? _availabilityDisableReasonForTests;

    /// <summary>Test-only gate: makes <see cref="IsAvailable"/> refuse before
    /// touching EGL. The standalone Linux test run uses it to skip native GL
    /// tests on headless runners; production callers never set it.</summary>
    internal static void DisableAvailabilityForTests(string? reason)
    {
        lock (Gate)
        {
            _availabilityDisableReasonForTests = reason;
        }
    }

    /// <summary>离屏渲染器是否可用（会真的去建一次 EGL 显示——用于诊断/测试的
    /// 显式探测，不要在渲染热路径上调用）。</summary>
    public static bool IsAvailable(out string reason)
    {
        lock (Gate)
        {
            // A seeded gave-up ledger is the more specific refusal: tests that
            // pin the ledger's terminal reason must see it even when the Linux
            // headless gate is active.
            if (Reprobe.GaveUpReason is { } gaveUp)
            {
                reason = gaveUp;
                return false;
            }
            if (_availabilityDisableReasonForTests is { } disabled)
            {
                reason = disabled;
                return false;
            }
            return EnsureState(out reason) is not null;
        }
    }

    /// <summary>
    /// [L29 2026-11-23 / lane-queue L13-F1] 借出离屏渲染器的 Impeller context 供
    /// DL **录制**用：取 Gate（跨整个录制会话持有——EGL 上下文同一线程独占，
    /// 并发渲染会把它抢走）→ MakeCurrent → 返回作用域。位图纹理上传发生在录制
    /// 期（<c>ImpellerBitmapBase.GetTexture → TextureCreateWithContentsNew</c> 是
    /// 调用线程上的 GL 调用），headless 线程上没有 current 上下文时上传必败；
    /// 作用域在 <c>ImpellerDrawingContextImpl.Dispose</c> 之后释放（还原上下文 +
    /// 退出 Gate）。失败返回 false（context/scope 为 null，reason 点名）——调用方
    /// 按旧的无 context 诚实出口降级（DrawBitmap 在 RequireContext 抛，带原因）。
    /// 嵌套/同线程重入安全（Monitor 可重入；同一 EGL 上下文重复 MakeCurrent 幂等）；
    /// 跨线程 Dispose 会被 <see cref="RecordingScope"/> 点名（Gate 归属线程）。
    /// <para>租约与 fence 硬帽的交互（L223）：租约期间 Gate 一直被持有；同线程的
    /// 回读等待受 <see cref="WaitFence"/> 的硬帽（≈60s）约束，但**别的线程**在
    /// Gate 上的排队不受硬帽约束（Monitor 没有超时）——录制会话本身没有时长
    /// 上限，所以这是有意的串行化语义，而不是可用硬帽兜住的挂死点。</para>
    /// </summary>
    internal static bool TryBeginRecording(out ImpellerContext? context, out IDisposable? scope, out string reason)
    {
        Monitor.Enter(Gate);
        var state = EnsureState(out reason);
        if (state is null)
        {
            Monitor.Exit(Gate);
            context = null;
            scope = null;
            return false;
        }

        IDisposable? current = null;
        try
        {
            current = state.Gl.MakeCurrent();
            context = state.Impeller;
            scope = new RecordingScope(Gate, current);
            return true;
        }
        catch (Exception ex)
        {
            // L291：作用域构造失败时 MakeCurrent 的作用域必须归还（否则 GL
            // current 泄漏），再退出 Gate。
            try { current?.Dispose(); } catch { /* 尽力而为：清理失败不盖住主异常 */ }
            Monitor.Exit(Gate);
            context = null;
            scope = null;
            reason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>录制作用域：Dispose 时还原之前的 GL current（MakeCurrent 的
    /// 作用域）并退出 <see cref="Gate"/>。幂等。</summary>
    private sealed class RecordingScope : IDisposable
    {
        private readonly object _gate;
        private IDisposable? _current;
        private int _disposed;

        public RecordingScope(object gate, IDisposable current)
        {
            _gate = gate;
            _current = current;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;
            try
            {
                _current?.Dispose();
            }
            finally
            {
                _current = null;
                try
                {
                    Monitor.Exit(_gate);
                }
                catch (SynchronizationLockException ex)
                {
                    // 跨线程 Dispose（录制上下文换了线程收尾）是调用方 bug——点名
                    // 而不是吞掉；Gate 仍由录制线程持有，后续该线程的任何 offscreen
                    // 调用（可重入锁）不受影响。
                    // L291：把 dispose-once 闩归零，让归属线程之后的 Dispose 还能
                    // 真正 Exit（此前闩已置 1，Gate 永久持有 = 进程内所有离屏工作
                    // 死锁，而不只是"少还一次"）。_current 已置空，不会二次还原。
                    System.Threading.Volatile.Write(ref _disposed, 0);
                    ImpellerBackendDiagnostics.Note("offscreen-recording-scope",
                        $"recording scope disposed on a different thread than acquired ({ex.Message}) — " +
                        "Gate remains held by the recording thread (its later Dispose can still release it)");
                }
            }
        }
    }

    /// <summary>
    /// 把 <paramref name="displayList"/> 画进 <paramref name="size"/> 大小的离屏
    /// FBO 并回读 <paramref name="destinationRgbaPremultiplied"/>（顶行优先、
    /// 紧密排列 RGBA8888 预乘，长度必须等于 width*height*4）。
    /// 失败返回 false 并给出可读原因（调用方据此抛"点名原因"的异常，绝不黑图）。
    /// <para>
    /// I34（2026-12-15）：读回受 <see cref="ImpellerOffscreenReadbackSwitch"/>
    /// 控制。缺省（=1/unset/未识别）= 本注释的原语义（渲染 + 读回，零变化）。
    /// 显式 =0 = 诊断模式：DL → wrapped-FBO → present 照常执行，**跳过
    /// glReadPixels 与行序翻转**（<see cref="TryRenderWithoutReadback"/> 同一条
    /// 路径），返回 true 但 destination **不被填充**——生产像素消费方
    /// （RTB/Layer 的 ReadPixelsOrThrow）在调本方法前就被点名拒绝，绝不会把
    /// 全零缓冲当像素缓存。首次调用打一条 <c>offscreen-readback:</c> ProbeLog
    /// 行（两种模式各一形，记录开关当时的状态）。
    /// </para>
    /// </summary>
    public static bool TryRender(
        ImpellerDisplayList displayList,
        PixelSize size,
        byte[] destinationRgbaPremultiplied,
        out string reason)
    {
        NoteReadbackSwitchOnce();
        if (!ImpellerOffscreenReadbackSwitch.ReadbackEnabled)
        {
            // I34 诊断模式：与 TryRenderWithoutReadback 同一条 skipReadback 路
            // （渲染照常、读回+翻转跳过）。destination 不填充；真像素消费方
            // 的点名拒绝在 ReadPixelsOrThrow 的开关闸上，到不了这里。
            return TryRenderCore(displayList, size, destinationRgbaPremultiplied: null,
                skipReadback: true, out reason);
        }

        return TryRenderCore(displayList, size, destinationRgbaPremultiplied,
            skipReadback: false, out reason);
    }

    /// <summary>I34：读回开关状态的一次性 ProbeLog 登记（首次 TryRender 时；
    /// 进程里每模式只打一行，重复由诊断层的同文折叠兜底）。GL 行为本体
    /// headless 证不了——真机核对靠 grep 这行。</summary>
    private static int _readbackSwitchNoted;

    private static void NoteReadbackSwitchOnce()
    {
        if (System.Threading.Interlocked.Exchange(ref _readbackSwitchNoted, 1) == 1)
            return;
        var raw = Environment.GetEnvironmentVariable(ImpellerOffscreenReadbackSwitch.EnvVar);
        ImpellerBackendDiagnostics.Note("offscreen-readback",
            ImpellerOffscreenReadbackSwitch.ReadbackEnabled
                ? ImpellerOffscreenReadbackSwitch.EnabledNote(raw)
                : ImpellerOffscreenReadbackSwitch.DisabledNote);
    }

    /// <summary>
    /// 诊断/基准接缝（2026-11-19 性能批）：与 <see cref="TryRender"/> 同一条
    /// DL → wrapped-FBO → present 路径，但**跳过 glReadPixels 与行序翻转**。
    /// 用来把"渲染成本"与"读回成本"分开测：离屏基准里 Impeller 的固定开销
    /// 2.85 ms 主要是每帧 4 MB 同步回读 + 1280 行 CPU 拷贝，不是引擎光栅。
    /// 生产路径（RenderTargetBitmap.Lock）永远走读回变体。
    /// </summary>
    public static bool TryRenderWithoutReadback(
        ImpellerDisplayList displayList,
        PixelSize size,
        out string reason)
        => TryRenderCore(displayList, size, destinationRgbaPremultiplied: null, skipReadback: true, out reason);

    /// <summary>
    /// D-1 批量接缝（双 PBO 轮换的"Begin"半边）：渲染 + 把回读 DMA 入队 + 立
    /// fence，<b>不等待</b>。返回的票据在 <see cref="CompleteReadback"/> 前可让
    /// CPU 去做任何别的事（典型：立刻 Begin 下一张，让第 N+1 帧的 GPU 光栅与
    /// 第 N 帧的 map+翻转重叠——这就是 5-10× 量级的来源）。无 PBO 能力的机器
    /// 上**降级为 Begin 内同步完成**（票据返回时已完成，像素照旧正确）。
    /// </summary>
    /// <param name="destinationRgbaPremultiplied">顶行优先目标缓冲（Complete
    /// 时填充；放弃票据则内容未定义）。长度必须等于 width*height*4。</param>
    public static bool TryBeginReadback(
        ImpellerDisplayList displayList,
        PixelSize size,
        byte[] destinationRgbaPremultiplied,
        out ImpellerReadbackTicket? ticket,
        out string reason)
    {
        ArgumentNullException.ThrowIfNull(displayList);
        ArgumentNullException.ThrowIfNull(destinationRgbaPremultiplied);
        reason = "";
        if (!ValidateReadbackTarget(size, destinationRgbaPremultiplied, out reason))
        {
            ticket = null;
            return false;
        }

        lock (Gate)
        {
            var state = EnsureState(out reason);
            if (state is null)
            {
                ticket = null;
                return false;
            }

            var gl = state.Gl;
            try
            {
                using (gl.MakeCurrent())
                {
                    // Robust（2026-11-21）：FBO 绑定的保存/恢复移进 MakeCurrent
                    // 作用域。基线在域外读（此刻 current 的是调用线程上**别的**
                    // 上下文——离屏上下文还没 current）、域外恢复（上下文已交还，
                    // BindFramebuffer 落到别的上下文或成 no-op）——两步都名不副实。
                    var previous = TryGetFramebufferBinding(gl);
                    try
                    {
                        EnsureFramebuffer(state, gl, size.Width, size.Height);
                        if (state.Fbo < 0)
                        {
                            reason = "离屏 FBO 创建失败（见上一条诊断）";
                            ticket = null;
                            return false;
                        }

                        ImpellerSurface? surface = null;
                        try
                        {
                            surface = RenderIntoFramebuffer(state, size, displayList, out reason);
                            if (surface is null)
                            {
                                ticket = null;
                                return false;
                            }

                            // Robust（2026-11-21）：回读前显式绑回本帧渲染的 FBO——
                            // wrapped-FBO 在 Present 之后留下什么绑定是引擎内部约定，
                            // "读谁"不能寄托在它身上（防御性一步，绑的只会是我们
                            // 自己的 FBO；失败则走既有异常→reason 路径）。
                            try { gl.GlInterface.BindFramebuffer(GlFramebuffer, state.Fbo); }
                            catch { /* 忽略：readback 自身的失败路径会接住 */ }

                            var rowBytes = checked(size.Width * 4);
                            var needed = checked((long)(size.Height - 1) * rowBytes + rowBytes);
                            var pbo = ResolvePbo(state, gl);
                            // [L29/L13-F3] EnqueueReadback 返回 null（fence 建不起来）
                            // 与 PBO 缺席同款处理：Begin 内同步读回（票据预完成）。
                            var enqueued = pbo is not null && ForceSyncReadbackForTests != true
                                ? EnqueueReadback(state, gl, pbo, size, destinationRgbaPremultiplied)
                                : null;
                            if (enqueued is not null)
                            {
                                ticket = enqueued;
                            }
                            else
                            {
                                // 诚实降级：ES2 无 PBO / fence 运行期 NULL → Begin 内同步读回（票据预完成）。
                                ReadbackSyncLocked(state, gl, size, destinationRgbaPremultiplied, needed, rowBytes);
                                ticket = PrecompletedTicket(pbo, size, destinationRgbaPremultiplied);
                            }

                            reason = "";
                            // 失败路径守卫（L152）：入队/同步读回成功 = 上下文健康。
                            Reprobe.OnSuccess();
                            return true;
                        }
                        finally
                        {
                            surface?.Dispose();
                        }
                    }
                    finally
                    {
                        RestoreFramebufferBinding(gl, previous);
                    }
                }
            }
            catch (Exception ex)
            {
                reason = $"{ex.GetType().Name}: {ex.Message}";
                ticket = null;
                // 失败路径守卫（L152）：同 TryRenderCore——有界释放/重探。
                NoteContextFailureLocked(reason);
                return false;
            }
        }
    }

    /// <summary>D-1 批量接缝的"Complete"半边：等 fence（1ms 驱动内阻塞片 +
    /// 线程让核的轮询，见 <see cref="WaitFence"/>）→ map PBO → 拷贝 → 行序
    /// 翻转进票据的目标缓冲。已完成的票据幂等返回 true——**失败的完成除外**
    /// （Robust 2026-11-21：<c>Failed</c> 票据返回 false 并点名原因，防止
    /// 调用方把从未填充的 Destination 当成功像素）。可在任意线程调用
    /// （自带 Gate + MakeCurrent）。</summary>
    public static bool CompleteReadback(ImpellerReadbackTicket ticket, out string reason)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        reason = "";
        lock (Gate)
        {
            if (ticket.Completed)
            {
                if (ticket.Failed)
                {
                    reason = "该票据的回读曾失败（fence 超时/WAIT_FAILED/映射失败）——Destination 未填充，" +
                             "不得当作像素使用；请重新渲染（Begin）一张新票据。";
                    return false;
                }

                if (ticket.Abandoned)
                {
                    // L291：放弃（未完成即 Dispose）与成功完成都表现为
                    // Completed=true；此前这里把它们混为一谈，调用方会把未定义
                    // 缓冲当像素上抛。
                    reason = "该票据已被放弃（未完成即 Dispose）——Destination 未填充，" +
                             "不得当作像素使用；请重新渲染（Begin）一张新票据。";
                    return false;
                }

                return true;
            }

            var state = EnsureState(out reason);
            if (state is null)
                return false;

            var gl = state.Gl;
            try
            {
                using (gl.MakeCurrent())
                {
                    CompleteTicket(state, gl, ticket);
                }

                // 失败路径守卫（L152）：fence 等到了、映射成功 = 上下文健康。
                Reprobe.OnSuccess();
                return true;
            }
            catch (Exception ex)
            {
                reason = $"{ex.GetType().Name}: {ex.Message}";
                // 失败路径守卫（L152）：fence 超硬帽/WAIT_FAILED 往往就是设备丢失的
                // 第一现场——按有界账本释放/重探；票据自身的 Failed 标记不动。
                NoteContextFailureLocked(reason);
                return false;
            }
        }
    }

    /// <summary>共享的入参校验（TryRender / TryBeginReadback 同一条）。</summary>
    private static bool ValidateReadbackTarget(PixelSize size, byte[] destination, out string reason)
    {
        reason = "";
        if (size.Width <= 0 || size.Height <= 0)
        {
            reason = $"离屏尺寸非法 {size.Width}x{size.Height}";
            return false;
        }

        if ((long)size.Width * size.Height > MaxPixels)
        {
            reason = $"离屏尺寸 {size.Width}x{size.Height} 超过上限 {MaxPixels} 像素";
            return false;
        }

        var rowBytes = checked(size.Width * 4);
        var needed = checked((size.Height - 1) * rowBytes + rowBytes);
        if (destination.Length < needed)
        {
            reason = $"目标缓冲 {destination.Length} 字节不足（需要 {needed}）";
            return false;
        }

        return true;
    }

    /// <summary>wrap FBO + 画 DL + present（TryRenderCore 与 TryBeginReadback
    /// 的公共段）。返回 null = 失败（reason 已填；surface 已在此释放，调用方
    /// 不会再拿到它）。
    /// <para>[L404 2026-12-17] Present 的返回码按本仓约定读（
    /// <see cref="IsPresentSuccess"/>：0 = 失败、非零 = 成功）。此前这里裸调
    /// <c>surface.Present();</c> 丢弃返回码——同一约定在
    /// ImpellerRenderBackendSelector 与 ImpellerVulkanProbe 都被显式判定，
    /// 唯独离屏路径不看。离屏虽不呈现到窗口，但 Present 失败意味着这一帧没被
    /// 引擎提交成功，后续 glReadPixels 读到的内容不可信，必须如实失败而不是
    /// 继续回读。</para></summary>
    private static ImpellerSurface? RenderIntoFramebuffer(
        OffscreenState state, PixelSize size, ImpellerDisplayList displayList, out string reason)
    {
        var surface = state.Impeller.SurfaceCreateWrappedFBONew(
            (ulong)state.Fbo,
            ImpellerPixelFormat.kImpellerPixelFormatRGBA8888,
            new ImpellerISize(size.Width, size.Height));
        if (surface is null)
        {
            reason = $"Impeller FBO wrap failed ({size.Width}x{size.Height})";
            return null;
        }

        var handedOff = false;
        try
        {
            if (surface.DrawDisplayList(displayList) == 0)
            {
                reason = "Impeller DrawDisplayList 失败（离屏）";
                return null;
            }

            // [L404] 错误查询（纯诊断，不参与成功/失败判定）：先排空陈旧错误，
            // 免得把之前命令留下的错误栽给 Present；Present 之后再读一次。
            // GL 的 swap 静默失败本身不可观察（窗口路径的 EGL swap 错误也不走
            // glGetError），这条日志是它能有的最好证人。
            var getError = ResolveGetError(state, state.Gl);
            if (getError is not null)
            {
                for (var i = 0; i < GlErrorDrainCap && getError() != GlNoError; i++) { }
            }

            var presented = surface.Present();

            if (getError is not null)
            {
                var glError = getError();
                if (glError != GlNoError)
                {
                    ImpellerBackendDiagnostics.Note("offscreen-present",
                        $"glGetError()=0x{glError:X} after Present (returned {presented}) — " +
                        "GL reports nothing for a failed swap, so this code is the only witness");
                }
            }

            if (!IsPresentSuccess(presented))
            {
                reason = $"Impeller Present 失败（离屏，返回 {presented}：本仓约定 0 = 失败）";
                ImpellerBackendDiagnostics.Note("offscreen-present",
                    $"surface.Present() returned {presented} (0 = failure) for a " +
                    $"{size.Width}x{size.Height} wrapped FBO → frame not submitted; readback not trusted");
                return null;
            }

            reason = "";
            handedOff = true;
            return surface;
        }
        finally
        {
            // [L404] 失败出口（含 Present 返回 0 与异常）都释放 surface：旧代码的
            // 失败 return 把它漏给了 GC，而 ImpellerSurface 没有可依赖的终结器。
            if (!handedOff)
            {
                try { surface.Dispose(); }
                catch (Exception ex)
                {
                    ImpellerBackendDiagnostics.Note("offscreen-present",
                        $"frame surface dispose after failure threw {ex.GetType().Name}: {ex.Message} → contained");
                }
            }
        }
    }

    /// <summary>无 PBO 机器上 Begin 的降级产物：票据已完成、无 fence 无槽位。
    /// CompleteReadback 对它幂等成功。</summary>
    private static ImpellerReadbackTicket PrecompletedTicket(PboSupport? pbo, PixelSize size, byte[] destination)
        => new()
        {
            Pbo = pbo,
            Slot = -1,
            Buffer = -1,
            Fence = IntPtr.Zero,
            Destination = destination,
            Width = size.Width,
            Height = size.Height,
            Completed = true,
        };

    /// <summary>PBO 能力解析（一次）。任一函数缺失 → null + 一次性诊断
    /// （不是 try-catch 吞错——是"探测到没有这条路"）。必须在上下文 current
    /// 时调用（GetProcAddress 本身不需要，但保持与 GL 段同域）。</summary>
    private static PboSupport? ResolvePbo(OffscreenState state, IGlContext gl)
    {
        if (state.Pbo is { } existing)
            return existing;
        if (state.PboUnsupportedReason is not null)
            return null;

        var g = gl.GlInterface;
        var names = new[]
        {
            "glGenBuffers", "glDeleteBuffers", "glBindBuffer", "glBufferData",
            "glMapBufferRange", "glUnmapBuffer", "glFenceSync", "glClientWaitSync", "glDeleteSync", "glReadPixels",
        };
        var ptrs = new IntPtr[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            ptrs[i] = g.GetProcAddress(names[i]);
            if (ptrs[i] == IntPtr.Zero)
            {
                state.PboUnsupportedReason = $"ES3 PBO/fence 族不完整（缺 {names[i]}）";
                ImpellerBackendDiagnostics.Note("offscreen-pbo",
                    $"unavailable → synchronous readback retained ({state.PboUnsupportedReason})");
                return null;
            }
        }

        var support = new PboSupport
        {
            GenBuffers = Marshal.GetDelegateForFunctionPointer<GenBuffersDel>(ptrs[0]),
            DeleteBuffers = Marshal.GetDelegateForFunctionPointer<DeleteBuffersDel>(ptrs[1]),
            BindBuffer = Marshal.GetDelegateForFunctionPointer<BindBufferDel>(ptrs[2]),
            BufferData = Marshal.GetDelegateForFunctionPointer<BufferDataDel>(ptrs[3]),
            MapBufferRange = Marshal.GetDelegateForFunctionPointer<MapBufferRangeDel>(ptrs[4]),
            UnmapBuffer = Marshal.GetDelegateForFunctionPointer<UnmapBufferDel>(ptrs[5]),
            FenceSync = Marshal.GetDelegateForFunctionPointer<FenceSyncDel>(ptrs[6]),
            ClientWaitSync = Marshal.GetDelegateForFunctionPointer<ClientWaitSyncDel>(ptrs[7]),
            DeleteSync = Marshal.GetDelegateForFunctionPointer<DeleteSyncDel>(ptrs[8]),
            ReadPixels = Marshal.GetDelegateForFunctionPointer<ReadPixelsDel>(ptrs[9]),
        };
        state.Pbo = support;
        ImpellerBackendDiagnostics.Note("offscreen-pbo", "available → async PBO readback enabled (double-buffer rotation)");
        return support;
    }

    /// <summary>[L404] glGetError 入口的惰性解析（诊断用，与 ReadPixelsDel 同款
    /// GetProcAddress 模式）。解析不到返回 null = 诊断降级，渲染行为不变。
    /// 结果缓存在 <see cref="OffscreenState.GetError"/>（一次解析）。</summary>
    private static GetErrorDel? ResolveGetError(OffscreenState state, IGlContext gl)
    {
        if (state.GetError is { } existing)
            return existing;
        var ptr = gl.GlInterface.GetProcAddress("glGetError");
        if (ptr == IntPtr.Zero)
            return null;
        state.GetError = Marshal.GetDelegateForFunctionPointer<GetErrorDel>(ptr);
        return state.GetError;
    }

    /// <summary>把当前 FBO 的回读 DMA 入队（上下文 current + FBO 已画完 present）。
    /// 槽位轮换：复用前先兑现旧票据（GL 命令按序，旧 DMA 几乎必然已完成，
    /// 这一步通常零等待）。
    /// [L29 2026-11-23 / lane-queue L13-F3] 返回 null = 栅栏建不起来（本机
    /// glFenceSync 运行期返回 NULL）——**降级信号，不是失败**：记一次诊断 +
    /// 把探测结论缓存进 <see cref="OffscreenState.Fence"/>（后续帧直接短路，
    /// 不再每帧重试注定失败的 fence），调用方回落既有同步直读路径（像素
    /// 逐字节同语义；fence 健康机器上 PBO 与同步的一致性由 LaneD 用例把门）。
    /// 旧行为（点名抛 → TryRender 整体失败 → RTB.Lock/Save 在这类机器上全断）
    /// 正是 L13-F3 要消灭的静默故障。</summary>
    private static ImpellerReadbackTicket? EnqueueReadback(
        OffscreenState state, IGlContext gl, PboSupport pbo, PixelSize size, byte[] destination)
    {
        // 惰性能力面短路：上一帧已经探明 fence 建不起来 → 不再白付 PBO 入队。
        if (state.Fence is { Available: false })
            return null;

        var slot = pbo.NextSlot;
        pbo.NextSlot = 1 - slot;

        if (pbo.Outstanding[slot] is { } staleTicket && !staleTicket.Completed)
            CompleteTicket(state, gl, staleTicket);
        pbo.Outstanding[slot] = null;

        if (!pbo.Created)
        {
            // GenBuffers 以 n=1 两次调用（out int 的 marshal 缓冲只有 4 字节，
            // n=2 会写穿——这不是理论问题，是签名形状决定的）。
            pbo.GenBuffers(1, out var a);
            pbo.GenBuffers(1, out var b);
            pbo.Buffers[0] = a;
            pbo.Buffers[1] = b;
            pbo.Created = true;
        }

        var needed = checked((nint)((long)size.Width * size.Height * 4));
        var buffer = pbo.Buffers[slot];
        pbo.BindBuffer(GlPixelPackBuffer, buffer);
        try
        {
            // orphan 旧内容后按本帧尺寸分配（STREAM_READ = 只写一次、GPU 写 CPU 读）。
            pbo.BufferData(GlPixelPackBuffer, needed, IntPtr.Zero, GlStreamRead);
            // PBO 绑定时 data 参数是 buffer 内偏移——0 即从头。
            pbo.ReadPixels(0, 0, size.Width, size.Height, GlRgba, GlUnsignedByte, IntPtr.Zero);
        }
        finally
        {
            pbo.BindBuffer(GlPixelPackBuffer, 0);
        }

        var fence = pbo.FenceSync(GlSyncGpuCommandsComplete, 0);
        if (fence == IntPtr.Zero)
        {
            // L13-F3 降级：诊断一次 + 缓存探测结论（后续帧短路）+ 交回调用方同步读。
            // PBO 里那条已入队的 ReadPixels DMA 是无害的废工（无后续绘制，帧内容
            // 不变，同步直读读到同一份像素）。
            ImpellerBackendDiagnostics.Note("offscreen-fence",
                "glFenceSync returned NULL at runtime (symbols resolve, fence unavailable — e.g. ANGLE " +
                "degradation) → degrading to synchronous readback (pixel-identical; lane-queue L13-F3)");
            state.Fence = new FenceProbeResult
            {
                Available = false,
                Reason = "glFenceSync 运行期返回 NULL（EnqueueReadback 实测降级）",
            };
            return null;
        }

        var ticket = new ImpellerReadbackTicket
        {
            Pbo = pbo,
            Slot = slot,
            Buffer = buffer,
            Fence = fence,
            Destination = destination,
            Width = size.Width,
            Height = size.Height,
        };
        pbo.Outstanding[slot] = ticket;
        return ticket;
    }

    /// <summary>等 fence → map → 拷贝 → 翻转。失败也把票据标记完成并删 fence
    /// （异常由调用方的 catch 换成 reason 字符串；绝不返回半新半旧的像素）。
    /// Robust（2026-11-21）：失败时置 <c>Failed</c>——"完成"只表示不再可重入，
    /// 不表示成功；CompleteReadback 对 Failed 票据返回 false。</summary>
    private static void CompleteTicket(OffscreenState state, IGlContext gl, ImpellerReadbackTicket ticket)
    {
        var pbo = ticket.Pbo!;
        try
        {
            WaitFence(pbo, ticket.Fence);

            var rowBytes = checked(ticket.Width * 4);
            var needed = checked((long)(ticket.Height - 1) * rowBytes + rowBytes);
            pbo.BindBuffer(GlPixelPackBuffer, ticket.Buffer);
            try
            {
                var ptr = pbo.MapBufferRange(GlPixelPackBuffer, IntPtr.Zero, (nint)needed, GlMapReadBit);
                if (ptr == IntPtr.Zero)
                    throw new InvalidOperationException("glMapBufferRange returned NULL（PBO 回读映射失败）");
                var staging = new byte[needed];
                Marshal.Copy(ptr, staging, 0, (int)needed); // needed ≤ MaxPixels*4 = 64MB → int 安全
                // [L404] glUnmapBuffer 返回 GLboolean（此前被丢弃）：0 = GL_FALSE
                // 表示映射期间缓冲内容已失效（上下文/缓冲被重置），staging 里的
                // 数据未定义。必须在翻转进 Destination **之前**判定，否则调用方
                // 拿到的是一张"成功的"垃圾像素图（本文件"绝不黑图冒充成功"）。
                var unmapped = pbo.UnmapBuffer(GlPixelPackBuffer);
                if (!IsUnmapSuccess(unmapped))
                    throw new InvalidOperationException(
                        $"glUnmapBuffer 返回 GL_FALSE（{unmapped}）——PBO 内容在映射期间失效，" +
                        "回读像素未定义，不得当作像素使用");
                ImpellerReadbackRows.FlipBottomUpToTopDown(
                    staging, rowBytes, ticket.Destination, rowBytes, ticket.Width, ticket.Height);
            }
            finally
            {
                pbo.BindBuffer(GlPixelPackBuffer, 0);
            }
        }
        catch
        {
            ticket.Failed = true;
            throw;
        }
        finally
        {
            try { pbo.DeleteSync(ticket.Fence); } catch { /* 防御性：回读收尾清理，上下文失效时删除失败无动作 */ }
            ticket.Completed = true;
            if (ticket.Slot >= 0 && ReferenceEquals(pbo.Outstanding[ticket.Slot], ticket))
                pbo.Outstanding[ticket.Slot] = null;
            System.Threading.Interlocked.Increment(ref ReadbackOps);
        }
    }

    /// <summary>fence 等待：1ms 驱动内阻塞片轮询（事件驱动的等——驱动在片内
    /// 高效阻塞，不是自旋烧核），片间 Thread.Yield；首片带 FLUSH_COMMANDS
    /// 确保 fence 之前的命令已提交。超过 <see cref="FencePollMaxSlices"/> 片后
    /// 改长等待（GL 规范：fence 必然 signaled），但到
    /// <see cref="FenceHardCapSlices"/>（Robust 2026-11-21：设备丢失时"必然
    /// signaled"不成立）或墙钟 <see cref="FenceHardCapSeconds"/> 为止——超时
    /// 抛异常而不是无限挂死，也绝不拿未完成的 DMA 冒充像素。
    /// <para>L223：长等待每片**有界**（<see cref="FenceLongWaitNanoseconds"/>），
    /// 不再是 GL_TIMEOUT_INFINITE——否则驱动不返回时硬帽永远数不到。调用方持有
    /// 离屏 Gate（本文件各入口）：一次 stuck fence 最多把离屏锁占住约 60s，这
    /// 正是"设备丢失时拒绝无限挂死"的点。</para>
    /// internal 供 Robust 测试注入假 ClientWaitSync 钉住状态机。</summary>
    internal static void WaitFence(PboSupport pbo, IntPtr fence)
    {
        var flushed = false;
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var slice = 0; ; slice++)
        {
            if (slice >= FenceHardCapSlices)
                throw new InvalidOperationException(
                    $"glClientWaitSync 在 {FenceHardCapSlices} 片（≈60s）内未 signaled——" +
                    "通常意味着设备丢失/驱动重置已使本上下文的命令流停摆；" +
                    "放弃等待（绝不返回未完成的 DMA 像素）。");

            ulong timeout;
            if (slice < FencePollMaxSlices)
            {
                timeout = FencePollSliceNanoseconds;
            }
            else
            {
                // 墙钟口径：长等待每片最长 1s，片数上限不再是时间上界。
                var remaining = FenceHardCapSeconds -
                    System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
                if (remaining <= 0)
                    throw new InvalidOperationException(
                        $"glClientWaitSync 在 ≈{FenceHardCapSeconds:F0}s 内未 signaled（墙钟硬帽）——" +
                        "通常意味着设备丢失/驱动重置已使本上下文的命令流停摆；" +
                        "放弃等待（绝不返回未完成的 DMA 像素）。");
                timeout = (ulong)(Math.Min(1.0, remaining) * 1_000_000_000.0);
            }

            var r = pbo.ClientWaitSync(
                fence,
                flushed ? 0 : GlSyncFlushCommandsBit,
                timeout);
            flushed = true;
            if (r == GlAlreadySignaled || r == GlConditionSatisfied)
                return;
            if (r == GlWaitFailed)
                throw new InvalidOperationException("glClientWaitSync 报告 WAIT_FAILED（sync 对象已损坏）");
            // GlTimeoutExpired → 让一次核再等下一片
            System.Threading.Thread.Yield();
        }
    }

    /// <summary>旧同步路径（字节原样保留）：glReadPixels 直进 pinned 客户端
    /// 内存 + 翻转。PBO 不可用 / 测试强制对照时走这条。</summary>
    private static void ReadbackSyncLocked(
        OffscreenState state, IGlContext gl, PixelSize size, byte[] destination, long needed, int rowBytes)
    {
        // [L404] GetProcAddress 的结果此前被直接喂给 GetDelegateForFunctionPointer：
        // 入口缺失时拿到的是空指针委托，调用即崩（不可读）。与 ResolvePbo 同款：
        // 显式点名失败，让上层把它收敛成 reason 而不是进程级访问违例。
        var readPixels = state.ReadPixels;
        if (readPixels is null)
        {
            var ptr = gl.GlInterface.GetProcAddress("glReadPixels");
            if (ptr == IntPtr.Zero)
                throw new InvalidOperationException("glReadPixels 入口不可解析（离屏 GLES 上下文异常）");
            readPixels = Marshal.GetDelegateForFunctionPointer<ReadPixelsDel>(ptr);
            state.ReadPixels = readPixels;
        }
        var buffer = new byte[needed];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            readPixels(0, 0, size.Width, size.Height, GlRgba, GlUnsignedByte,
                handle.AddrOfPinnedObject());
        }
        finally
        {
            handle.Free();
        }

        ImpellerReadbackRows.FlipBottomUpToTopDown(buffer, rowBytes, destination, rowBytes, size.Width, size.Height);
        System.Threading.Interlocked.Increment(ref ReadbackOps);
    }

    private static void RestoreFramebufferBinding(IGlContext gl, int previous)
    {
        if (previous >= 0)
        {
            try { gl.GlInterface.BindFramebuffer(GlFramebuffer, previous); }
            catch { /* 恢复失败不该盖掉主结果 */ }
        }
    }

    private static bool TryRenderCore(
        ImpellerDisplayList displayList,
        PixelSize size,
        byte[]? destinationRgbaPremultiplied,
        bool skipReadback,
        out string reason)
    {
        ArgumentNullException.ThrowIfNull(displayList);
        if (!skipReadback)
            ArgumentNullException.ThrowIfNull(destinationRgbaPremultiplied);
        reason = "";

        var rowBytes = checked(size.Width * 4);
        var needed = checked((size.Height - 1) * rowBytes + rowBytes);
        if (!skipReadback && !ValidateReadbackTarget(size, destinationRgbaPremultiplied!, out reason))
            return false;
        if (skipReadback && (size.Width <= 0 || size.Height <= 0))
        {
            reason = $"离屏尺寸非法 {size.Width}x{size.Height}";
            return false;
        }
        if (skipReadback && (long)size.Width * size.Height > MaxPixels)
        {
            reason = $"离屏尺寸 {size.Width}x{size.Height} 超过上限 {MaxPixels} 像素";
            return false;
        }

        lock (Gate)
        {
            var state = EnsureState(out reason);
            if (state is null)
                return false;

            var gl = state.Gl;
            try
            {
                using (gl.MakeCurrent())
                {
                    // Robust（2026-11-21）：同 TryBeginReadback——绑定的保存/恢复
                    // 移进 MakeCurrent 作用域（基线的域外读/域外恢复名不副实）。
                    var previous = TryGetFramebufferBinding(gl);
                    try
                    {
                        EnsureFramebuffer(state, gl, size.Width, size.Height);
                        if (state.Fbo < 0)
                        {
                            reason = "离屏 FBO 创建失败（见上一条诊断）";
                            return false;
                        }

                        ImpellerSurface? surface = null;
                        try
                        {
                            surface = RenderIntoFramebuffer(state, size, displayList, out reason);
                            if (surface is null)
                                return false;

                            if (skipReadback)
                            {
                                Reprobe.OnSuccess(); // 失败路径守卫（L152）：同上，走通即清零
                                return true;
                            }

                            // Robust（2026-11-21）：回读前显式绑回本帧渲染的 FBO
                            //（"读谁"不寄托在引擎 Present 后留下的绑定上）。
                            try { gl.GlInterface.BindFramebuffer(GlFramebuffer, state.Fbo); }
                            catch { /* 忽略：readback 自身的失败路径会接住 */ }

                            // D-1：能力可用（且未被测试强制同步）→ PBO 路径。同一帧内
                            // Begin+Complete，语义与旧路径完全一致（返回时像素已就位），
                            // 差别只在驱动内部没有客户端内存读回的强制 flush。
                            // [L29/L13-F3] EnqueueReadback 返回 null（fence 运行期
                            // NULL，本机 2026-11-22 起实测在场）→ 同步直读降级，
                            // 不再把整条 TryRender 判死。
                            var pbo = ResolvePbo(state, gl);
                            var ticket = pbo is not null && ForceSyncReadbackForTests != true
                                ? EnqueueReadback(state, gl, pbo, size, destinationRgbaPremultiplied!)
                                : null;
                            if (ticket is not null)
                            {
                                CompleteTicket(state, gl, ticket);
                            }
                            else
                            {
                                ReadbackSyncLocked(state, gl, size, destinationRgbaPremultiplied!, needed, rowBytes);
                            }
                        }
                        finally
                        {
                            surface?.Dispose();
                        }
                    }
                    finally
                    {
                        RestoreFramebufferBinding(gl, previous);
                    }
                }

                // 失败路径守卫（L152）：整帧走通 = 上下文健康，清零失败账本。
                Reprobe.OnSuccess();
                return true;
            }
            catch (Exception ex)
            {
                reason = $"{ex.GetType().Name}: {ex.Message}";
                // 失败路径守卫（L152）：上下文可能已丢失——按有界账本释放/重探，
                // 绝不让同一次损坏的上下文在每次调用上无限重演。
                NoteContextFailureLocked(reason);
                return false;
            }
        }
    }

    private static int TryGetFramebufferBinding(IGlContext gl)
    {
        try
        {
            gl.GlInterface.GetIntegerv(GlFramebufferBinding, out var bound);
            return bound;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>测试接缝：释放离屏上下文（正常路径永不释放——进程生命周期）。
    /// 有界重探账本一并复位（测试之间不互相污染"已放弃"标记）。</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Reprobe.Reset();
            ReleaseStateLocked();
        }
    }

    /// <summary>失败路径守卫（L152）：释放当前离屏状态并置空，让下一次调用重探。
    /// 尽力而为——上下文已丢失时析构本身可能失败，清理异常绝不掩盖主失败。
    /// 只在 <see cref="Gate"/> 内调用。</summary>
    private static void ReleaseStateLocked()
    {
        var state = _state;
        _state = null;
        if (state is null)
            return;

        try { state.Impeller.Dispose(); } catch { /* 尽力而为：丢失的上下文析构可能失败 */ }
        try { state.Gl.Dispose(); } catch { /* 同上 */ }
        try { state.Display.Dispose(); } catch { /* 同上 */ }
    }

    /// <summary>失败路径守卫（L152）：记一次离屏上下文失败并按有界账本决定
    /// 是否释放状态等待重探。只在 <see cref="Gate"/> 内调用（各处 catch 已持锁）。
    /// 无论账本给不给重探机会，旧状态都被释放（它已经坏了）；差别只在
    /// 「下次 EnsureState 重建」与「下次 EnsureState 直接报放弃原因」。</summary>
    private static void NoteContextFailureLocked(string reason)
    {
        if (Reprobe.OnFailure(reason))
        {
            ImpellerBackendDiagnostics.Note("offscreen-context",
                $"context failure #{Reprobe.Attempts}/{ContextReprobeLedger.MaxAttempts}: " +
                $"releasing offscreen state for one bounded re-probe ({reason})");
        }
        else
        {
            ImpellerBackendDiagnostics.Note("offscreen-context", Reprobe.GaveUpReason!);
        }

        ReleaseStateLocked();
    }

    /// <summary>测试接缝：有界重探账本的当前尝试数（只读）。</summary>
    internal static int ContextReprobeAttemptsForTests
    {
        get { lock (Gate) return Reprobe.Attempts; }
    }

    /// <summary>测试接缝：当前放弃原因（null = 未放弃）。</summary>
    internal static string? ContextReprobeGaveUpReasonForTests
    {
        get { lock (Gate) return Reprobe.GaveUpReason; }
    }

    /// <summary>测试接缝：预置账本状态（模拟历史失败），让 EnsureState 的
    /// 拒绝分支不碰 EGL 也能被钉住。<paramref name="gaveUpReason"/> 为 null
    /// 时只设尝试数。</summary>
    internal static void SeedContextReprobeForTests(int attempts, string? gaveUpReason)
    {
        lock (Gate) Reprobe.Seed(attempts, gaveUpReason);
    }

    private static OffscreenState? EnsureState(out string reason)
    {
        reason = "";
        if (_state is { } existing)
            return existing;

        // 失败路径守卫（L152）：上下文已判失且重探耗尽 → 直接报同一条原因，
        // 不再每次调用都碰 EGL（失败即标记、不无限重试）。
        if (Reprobe.GaveUpReason is { } gaveUp)
        {
            reason = gaveUp;
            return null;
        }

        var eglLib = ImpellerGlProbe.TryLoadEgl(out var getProcExportName);
        if (eglLib == IntPtr.Zero)
        {
            reason = "EGL 库不可加载（Windows: av_libglesv2.dll；Linux: libEGL.so.1）";
            return null;
        }

        var display = ImpellerGlProbe.TryCreateEglDisplay(eglLib, getProcExportName, out var diag);
        if (display is null)
        {
            reason = $"EGL 显示不可用（{diag}）";
            return null;
        }

        // 失败路径守卫（L119 2026-12-17）：CreateContext 在无 GPU/驱动坏掉时可以
        // 抛（此前异常直接穿出 EnsureState → TryRender 违约抛出而不是"false +
        // 可读原因"，IsAvailable 也不再是 never-throw 的探测面）。异常与 null 同
        // 一处清理：先放 display，再如实报因。
        IGlContext? glContext = null;
        try
        {
            // 不点名具体返回类型（Avalonia 的 EGL 实现类）—— 只按接口取用。
            if (display.CreateContext(new Avalonia.OpenGL.Egl.EglContextOptions()) is IGlContext created)
                glContext = created;
        }
        catch (Exception ex)
        {
            display.Dispose();
            reason = $"EGL 上下文创建抛异常（{ex.GetType().Name}: {ex.Message}）";
            return null;
        }

        if (glContext is null)
        {
            display.Dispose();
            reason = "EGL 上下文不可用";
            return null;
        }

        ImpellerContext? impeller = null;
        try
        {
            using (glContext.MakeCurrent())
            {
                impeller = ImpellerContext.CreateOpenGLESNew(glContext.GlInterface.GetProcAddress);
            }
        }
        catch (Exception ex)
        {
            reason = $"{ex.GetType().Name}: {ex.Message}";
            glContext.Dispose();
            display.Dispose();
            return null;
        }

        if (impeller is null)
        {
            // Robust（2026-11-21）：基线在 using 内提前 return，绕过了这段共享
            // 清理——CreateOpenGLESNew 返回 null（引擎库在、GLES 起不来）的机器
            // 上每次 EnsureState 重试都泄漏一个 EglDisplay + IGlContext。失败
            // 不缓存（下次调用重试），所以这是"按调用次数线性泄漏"的真实路径。
            reason = "Impeller GLES 上下文创建失败（离屏）";
            glContext.Dispose();
            display.Dispose();
            return null;
        }

        var state = new OffscreenState
        {
            Display = display,
            Gl = glContext,
            Impeller = impeller,
        };
        _state = state;
        return state;
    }

    /// <summary>创建（或按新尺寸重建）离屏纹理 + FBO。失败时把 Fbo 留在 -1 并
    /// 记一条诊断——调用方据 <c>Fbo &lt; 0</c> 报错，不会画进一个空 FBO 冒充成功。</summary>
    private static void EnsureFramebuffer(OffscreenState state, IGlContext gl, int width, int height)
    {
        if (state.Fbo >= 0 && state.FboWidth == width && state.FboHeight == height)
            return;

        var glInterface = gl.GlInterface;

        // 旧 FBO/纹理先放（尺寸变化时）。两者都是我们建的，删除是安全的。
        if (state.Fbo >= 0)
        {
            try { glInterface.BindFramebuffer(GlFramebuffer, 0); } catch { /* 防御性：GL 状态复位，上下文失效时解绑失败无动作 */ }
            glInterface.DeleteFramebuffer(state.Fbo);
            glInterface.DeleteTexture(state.Texture);
            state.Fbo = -1;
            state.Texture = -1;
        }

        var texture = glInterface.GenTexture();
        glInterface.BindTexture(GlTexture2D, texture);
        glInterface.TexImage2D(GlTexture2D, 0, GlRgba8, width, height, 0, GlRgba, GlUnsignedByte, IntPtr.Zero);
        glInterface.TexParameteri(GlTexture2D, GlTextureMinFilter, GlNearest);
        glInterface.TexParameteri(GlTexture2D, GlTextureMagFilter, GlNearest);
        glInterface.TexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
        glInterface.TexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);

        var fbo = glInterface.GenFramebuffer();
        glInterface.BindFramebuffer(GlFramebuffer, fbo);
        glInterface.FramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GlTexture2D, texture, 0);
        var status = glInterface.CheckFramebufferStatus(GlFramebuffer);
        if (status != GlFramebufferComplete)
        {
            try { glInterface.BindFramebuffer(GlFramebuffer, 0); } catch { /* 防御性：GL 状态复位，不完整的 FBO 弃建前解绑失败无动作 */ }
            glInterface.DeleteFramebuffer(fbo);
            glInterface.DeleteTexture(texture);
            ImpellerBackendDiagnostics.Note("offscreen-fbo",
                $"FBO incomplete (status=0x{status:X}, {width}x{height})");
            return;
        }

        state.Texture = texture;
        state.Fbo = fbo;
        state.FboWidth = width;
        state.FboHeight = height;
    }
}