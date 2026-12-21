using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Avalonia.Impeller.Platform;
using NImpeller;

namespace Avalonia.Impeller.Media;

/// <summary>
/// 按 (位图, context) 记账的纹理缓存（Lane R3，handoff-impeller-r3.md）。
///
/// 背景（评估 B-5）：旧实现（ImpellerBitmapBase._texture 单字段）里第二个窗口
/// 复用第一个窗口上传的纹理——GL 句柄跨上下文，轻则黑图重则驱动错误。多窗口
/// 各持一个 ImpellerContext（ImpellerWindowSurface），所以缓存的正确键是
/// <c>(位图, context)</c>：同一 context 同一位图命中即复用，跨 context 必然重传。
///
/// 结构：<c>ConditionalWeakTable&lt;位图, Dictionary&lt;context, 纹理&gt;&gt;</c>。
/// 外层 CWT 键是位图——位图被 GC，整条记录（连同内层字典与其纹理）一起蒸发，
/// 缓存天然不钉死位图；位图显式 Dispose 时经 <see cref="TakeAll"/> 即时清账。
/// 内层字典键是 context（引用相等；ImpellerContext 不重写 Equals）——context
/// 死亡不靠 GC，靠 R2 落地的 <see cref="ImpellerContextLifetime.ContextDisposing"/>
/// 事件（本类静态构造器订阅，handoff 指定的唯一失效通知；I4 的
/// ImpellerWindowSurface.cs 一字未改，public static event 直接消费）。
///
/// 线程模型：native 上传（TextureCreateWithContentsNew）在 <see cref="Gate"/> 之外
/// （多窗口并行上传不被全局锁串住）；一切结构操作（Store 读写、枚举、驱逐收集）
/// 都在 Gate 内，CWT 枚举因此永远与写互斥。位图自身 <c>_gate</c>（见
/// ImpellerBitmapBase）管上传串行与 RGBA 钉住；锁序恒为
/// <c>位图._gate → Gate</c>，驱逐只拿 Gate——无环，无死锁。
///
/// GLES 线程亲和（impeller.h）：窗口 context 在非创建线程 Dispose 时被
/// 策略性泄漏（ImpellerWindowSurface.Dispose 的诊断行），但
/// <see cref="ImpellerContextLifetime.ContextDisposing"/> 照发——**驱逐不受泄漏
/// 路径影响**（事件先于 context 释放/泄漏判定触发，此刻 context 本体还活着）。
///
/// D-5（2026-11-20，车道 D）：内存预算。基线无任何上界——CPU RGBA 钉住副本
/// 由位图自身持有（ImpellerBitmapBase._rgba），而**每 context 的 GPU 纹理**
/// 只受 GC 驱动：长会话反复开大图（多窗口再翻倍）时缓存字节单调增长。本批
/// 给缓存本身加字节账：每条 (位图, context) 记其 RGBA8888 上传尺寸
/// （w*h*4，与上传描述符同源），超过预算按**插入序**驱逐最旧（任务书 D-5
/// 裁决：Dictionary/List 保序即可，无需真 LRU——被驱逐的下次绘制重上传，
/// 现有三路失效路径之外的第四条，同一安全形状：锁外 Dispose）。
///
/// 账的漂移与对账：位图被 GC 蒸发（CWT 语义）没有任何回调——增量账只增不减
/// 会慢慢漂高。对策是**超限时先对账再驱逐**：枚举 CWT（枚举只吐活键）重建
/// 槽位表并重算精确总额，然后仍超限才真的驱逐。对账 O(缓存条数)，只在超限
/// 这一罕见时刻发生。
/// </summary>
internal static class ImpellerTextureCache
{
    /// <summary>默认预算：512 MiB（= 8 张 8192² 或 128 张 1024² RGBA——绘图
    /// 应用的常用位图工作集之上留一倍余量）。环境变量
    /// <c>DASHSTUDIO_IMPELLER_TEXTURE_CACHE_BUDGET</c> 覆盖（字节数；≤0 显式
    /// 关闭预算；解析失败回落默认并记一条诊断）。</summary>
    internal const long DefaultBudgetBytes = 512L * 1024 * 1024;

    /// <summary>预算关闭的哨兵（不是 long.MaxValue——对账比较直接用
    /// <c>&gt; budget</c>，MaxValue 永不触发也一样，哨兵只是让语义可读）。</summary>
    private const long UnlimitedBytes = -1;

    private static readonly long EnvBudgetBytes = ParseEnvBudget();

    /// <summary>结构操作的互斥（含 Store 的 CWT 枚举与驱逐收集）。native 上传
    /// 与纹理 Dispose 不在其内。</summary>
    private static readonly object Gate = new();

    /// <summary>外层 CWT 键=位图：位图死→整条蒸发（CWT 语义兜底）；位图显式
    /// Dispose→TakeAll 即时清账。值=该位图对各 context 的纹理表。</summary>
    private static readonly ConditionalWeakTable<ImpellerBitmapBase, Dictionary<ImpellerContext, ImpellerTexture>> Store = new();

    /// <summary>D-5 插入序账本：槽位持位图的**弱引用**（强引用会把位图钉住，
    /// CWT 的存在意义就没了）+ context 强引用（context 死亡有事件通知，不靠
    /// GC）+ 字节数。List 保插入序 = 驱逐从最旧开始。</summary>
    private static readonly List<Slot> Order = new();

    private static long _trackedBytes;
    private static bool _evictionNoted;

    /// <summary>Robust（2026-11-21）：驱逐后仍超限的一次性诊断是否已记。</summary>
    private static bool _overBudgetResidueNoted;

    /// <summary>测试覆盖（null = 用环境/默认）。</summary>
    internal static long? BudgetBytesOverrideForTests;

    private sealed record Slot(WeakReference<ImpellerBitmapBase> Bitmap, ImpellerContext Context, long Bytes);

    internal static long EffectiveBudgetBytes => BudgetBytesOverrideForTests ?? EnvBudgetBytes;

    private static long ParseEnvBudget()
    {
        var raw = Environment.GetEnvironmentVariable("DASHSTUDIO_IMPELLER_TEXTURE_CACHE_BUDGET");
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultBudgetBytes;
        if (long.TryParse(raw, out var parsed))
            return parsed > 0 ? parsed : UnlimitedBytes;
        ImpellerBackendDiagnostics.Note("texture-cache",
            $"budget env DASHSTUDIO_IMPELLER_TEXTURE_CACHE_BUDGET='{raw}' is not a number → default {DefaultBudgetBytes} bytes");
        return DefaultBudgetBytes;
    }

    static ImpellerTextureCache()
    {
        // 订阅 R2 的生命周期事件（handoff-r3 §1：模块初始化即可，静态事件、
        // 进程生命周期）。处理器只把 context 当身份键，不触碰 context 本体。
        ImpellerContextLifetime.ContextDisposing += EvictContext;
    }

    /// <summary>命中查询：同一 (位图, context) 且位图内容没脏。调用方（
    /// ImpellerBitmapBase.GetTexture）持有位图自己的锁，本方法再取 Gate——
    /// 保证与 Replace/TakeAll/EvictContext 的结构写互斥。</summary>
    public static bool TryGet(ImpellerBitmapBase bitmap, ImpellerContext context, [NotNullWhen(true)] out ImpellerTexture? texture)
    {
        lock (Gate)
        {
            if (Store.TryGetValue(bitmap, out var entries)
                && entries.TryGetValue(context, out texture))
            {
                return true;
            }
        }

        texture = null;
        return false;
    }

    /// <summary>
    /// 上传成功后的记账。若 <paramref name="invalidateOthers"/>（内容换版），
    /// 返回该位图**其余所有 context** 的旧纹理（调用方锁外 Dispose）——旧内容
    /// 纹理一律过期，留着就是下次 miss 前"命中旧版本"的坑；若 false（内容没变、
    /// 单纯 miss），只存新条目、别的 context 的有效纹理原样保留（否则双窗口
    /// 交替画一张不可变位图会每次 miss 重传）。
    /// D-5：记账后若超预算，追加**插入序最旧**的驱逐受害者（同样锁外 Dispose，
    /// 与既有 stale 同一纪律）；刚存入的条目永不被这次驱逐摘走。
    /// </summary>
    public static List<ImpellerTexture> Replace(
        ImpellerBitmapBase bitmap, ImpellerContext context, ImpellerTexture texture, bool invalidateOthers)
    {
        List<ImpellerTexture> stale = new();
        lock (Gate)
        {
            var entries = Store.GetValue(bitmap, static _ => new Dictionary<ImpellerContext, ImpellerTexture>());
            if (invalidateOthers && entries.Count > 0)
            {
                foreach (var (deadContext, _) in entries)
                    RemoveSlotLocked(bitmap, deadContext);
                stale.AddRange(entries.Values);
                entries.Clear();
            }

            var alreadyTracked = ContainsSlotLocked(bitmap, context);
            entries[context] = texture;
            if (!alreadyTracked)
            {
                var bytes = EstimateTextureBytes(bitmap);
                Order.Add(new Slot(new WeakReference<ImpellerBitmapBase>(bitmap), context, bytes));
                _trackedBytes += bytes;
            }

            // D-5：超限 → 先对账（GC 蒸发的账目校正）再按插入序驱逐。
            if (EffectiveBudgetBytes > 0 && _trackedBytes > EffectiveBudgetBytes)
                CollectBudgetEvictionsLocked(protectBitmap: bitmap, protectContext: context, stale);
        }

        return stale;
    }

    /// <summary>
    /// 位图 Dispose 清账：摘除外层条目、返回全部纹理（调用方锁外 Dispose）。
    /// 之后该位图在缓存里零痕迹。D-5：槽位与字节一并出账。
    /// </summary>
    public static List<ImpellerTexture> TakeAll(ImpellerBitmapBase bitmap)
    {
        List<ImpellerTexture> taken = new();
        lock (Gate)
        {
            if (Store.TryGetValue(bitmap, out var entries))
            {
                foreach (var (context, _) in entries)
                    RemoveSlotLocked(bitmap, context);
                taken.AddRange(entries.Values);
                Store.Remove(bitmap);
            }
        }

        return taken;
    }

    /// <summary>
    /// <see cref="ImpellerContextLifetime.ContextDisposing"/> 处理器：把一个即将
    /// 释放（或被策略性泄漏）的窗口 context 名下、所有位图的纹理全部驱逐。
    ///
    /// 诚实边界（handoff-r3 §1 警告）：处理器**不触碰 context 本体**——它可能已在
    /// 拆毁路径上，这里只把它当身份键做引用相等查找。驱逐发生在事件里、即
    /// ImpellerWindowSurface.Dispose 释放/泄漏 context **之前**，所以此刻在锁外
    /// Dispose 这些纹理是安全的：释放的是我们这一份 refcount（SafeHandle →
    /// ImpellerTextureRelease），native 纹理对象由 context 自己的引用保活到它的
    /// 析构。反过来"只丢引用不 Dispose"才是错的——SafeHandle 的 critical
    /// finalizer 会在 GC 后的某个不确定时刻对 native 指针调
    /// ImpellerTextureRelease，若那时 native context 已析构就是 use-after-free。
    /// </summary>
    private static void EvictContext(ImpellerContext context)
    {
        List<ImpellerTexture> evicted;
        lock (Gate)
        {
            evicted = new List<ImpellerTexture>();
            // CWT 枚举只在 Gate 内做（所有 Gate 外对 Store 的并发访问为零）。
            // 驱逐后变成空表的位图条目一并摘掉（CWT 不能在枚举中改，先收集）。
            List<ImpellerBitmapBase>? drained = null;
            foreach (var (bitmap, entries) in Store)
            {
                if (entries.Remove(context, out var texture))
                {
                    evicted.Add(texture);
                    RemoveSlotLocked(bitmap, context); // D-5：槽位与字节出账（context 死亡驱逐不因预算短路）
                    if (entries.Count == 0)
                    {
                        (drained ??= new List<ImpellerBitmapBase>()).Add(bitmap);
                    }
                }
            }

            if (drained is not null)
            {
                foreach (var bitmap in drained)
                {
                    Store.Remove(bitmap); // 空表不占记账：TrackedBitmapCount 才说得准
                }
            }
        }

        foreach (var texture in evicted)
        {
            texture.Dispose();
        }
    }

    // ---- D-5：账本与预算 ---------------------------------------------------------

    /// <summary>一条 (位图, context) 的 GPU 纹理字节估计：上传描述符就是位图
    /// 尺寸的 RGBA8888（ImpellerBitmapBase.GetTexture 的 descriptor），所以
    /// w*h*4 与真实上传一致——这不是估算，是同一份事实的算术。</summary>
    internal static long EstimateTextureBytes(ImpellerBitmapBase bitmap)
        => checked((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4);

    /// <summary>槽位出账（锁内）。找不到 = 从未入账或已出账，安静返回。</summary>
    private static void RemoveSlotLocked(ImpellerBitmapBase bitmap, ImpellerContext context)
    {
        for (var i = 0; i < Order.Count; i++)
        {
            if (ReferenceEquals(Order[i].Context, context)
                && Order[i].Bitmap.TryGetTarget(out var slotBitmap)
                && ReferenceEquals(slotBitmap, bitmap))
            {
                _trackedBytes -= Order[i].Bytes;
                Order.RemoveAt(i);
                return;
            }
        }
    }

    private static bool ContainsSlotLocked(ImpellerBitmapBase bitmap, ImpellerContext context)
    {
        foreach (var slot in Order)
        {
            if (ReferenceEquals(slot.Context, context)
                && slot.Bitmap.TryGetTarget(out var slotBitmap)
                && ReferenceEquals(slotBitmap, bitmap))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 超限驱逐（锁内收集，纹理由调用方随 stale 一起在锁外 Dispose）。三步：
    /// ① 对账——枚举 CWT 重建槽位表（死弱引用出账；字节以活条目重算，增量
    /// 账的漂移一次清零）；② 仍超限 → 按插入序从最旧开始摘（被保护的刚存入
    /// 条目除外），同时从内层字典移除（下次 TryGet miss → 重上传）；③ 首次
    /// 驱逐记一条诊断（含字节数与预算——"内存上界"要可观测，不能只靠不崩）。
    /// </summary>
    private static void CollectBudgetEvictionsLocked(
        ImpellerBitmapBase protectBitmap, ImpellerContext protectContext, List<ImpellerTexture> victims)
    {
        // ① 对账。
        var live = new List<Slot>();
        long exact = 0;
        foreach (var (bitmap, entries) in Store)
        {
            foreach (var (context, texture) in entries)
            {
                var bytes = EstimateTextureBytes(bitmap);
                live.Add(new Slot(new WeakReference<ImpellerBitmapBase>(bitmap), context, bytes));
                exact += bytes;
            }
        }

        Order.Clear();
        Order.AddRange(live);
        var drifted = _trackedBytes - exact;
        _trackedBytes = exact;
        if (drifted > 0 && !_evictionNoted)
            ImpellerBackendDiagnostics.Note("texture-cache",
                $"ledger reconciled: {drifted} bytes of GC-evaporated bookkeeping removed before budget check");

        // ② 驱逐（插入序 = List 头）。
        var budget = EffectiveBudgetBytes;
        var index = 0;
        while (_trackedBytes > budget && index < Order.Count)
        {
            var slot = Order[index];
            var isProtected = ReferenceEquals(slot.Context, protectContext)
                && slot.Bitmap.TryGetTarget(out var slotBitmap)
                && ReferenceEquals(slotBitmap, protectBitmap);
            if (isProtected)
            {
                index++;
                continue;
            }

            if (slot.Bitmap.TryGetTarget(out var bitmap)
                && Store.TryGetValue(bitmap, out var entries)
                && entries.Remove(slot.Context, out var texture))
            {
                victims.Add(texture);
                if (entries.Count == 0)
                    Store.Remove(bitmap);
            }

            _trackedBytes -= slot.Bytes;
            Order.RemoveAt(index); // 不 index++：List 头摘除后下一个顶上来
        }

        // Robust（2026-11-21）：驱逐扫完仍超限 = 预算装不下当前工作集的最小
        // 形态（单条大于预算，或只剩受保护的新条目）。基线此刻一声不吭——
        // 操作者从外面只看到"内存比配置高"，分不清"预算太小"还是"账坏了"。
        // 一次性把事实说出来（含是否因保护而豁免）。
        if (_trackedBytes > budget && !_overBudgetResidueNoted)
        {
            _overBudgetResidueNoted = true;
            ImpellerBackendDiagnostics.Note("texture-cache",
                $"still over budget after eviction: {_trackedBytes}/{budget} bytes retained " +
                "(working set minimum exceeds the budget — single bitmap larger than the budget, or only the " +
                "just-uploaded entry remains; entries are kept, not dropped, so draws stay correct at the cost of memory)");
        }

        if (victims.Count > 0 && !_evictionNoted)
        {
            _evictionNoted = true;
            ImpellerBackendDiagnostics.Note("texture-cache",
                $"budget eviction: {victims.Count} texture(s) evicted, {_trackedBytes}/{budget} bytes retained " +
                "(oldest-first; evicted bitmaps re-upload on next draw)");
        }
    }

    /// <summary>仍在缓存里记账的位图数（诊断/测试；驱逐与位图 Dispose 后归零）。</summary>
    internal static int TrackedBitmapCount
    {
        get
        {
            lock (Gate)
            {
                var count = 0;
                foreach (var _ in Store)
                {
                    count++;
                }

                return count;
            }
        }
    }

    /// <summary>D-5：当前账面 GPU 纹理字节数（增量值——GC 蒸发部分在对账后才
    /// 校正；测试断言守恒用它）。</summary>
    internal static long TrackedBytes
    {
        get { lock (Gate) { return _trackedBytes; } }
    }

    /// <summary>D-5：插入序槽位数（测试）。</summary>
    internal static int TrackedSlotCount
    {
        get { lock (Gate) { return Order.Count; } }
    }

    /// <summary>D-5 测试缝：手动对账（把 GC 蒸发的账目立刻校正）。</summary>
    internal static void ReconcileForTests()
    {
        lock (Gate)
        {
            if (EffectiveBudgetBytes <= 0)
                return;
            var scratch = new List<ImpellerTexture>();
            // 借道驱逐收集的第①步：直接以当前账触发一次"零驱逐对账"——把预算
            // 暂时抬到当前值以上即可只对账不驱逐。
            var saved = BudgetBytesOverrideForTests;
            BudgetBytesOverrideForTests = _trackedBytes > 0 ? _trackedBytes + 1 : 1;
            try
            {
                // protect 一个不存在的组合 → 无一被驱逐，纯对账。
                CollectBudgetEvictionsLocked(
                    protectBitmap: null!,
                    protectContext: null!,
                    victims: scratch);
            }
            finally
            {
                BudgetBytesOverrideForTests = saved;
                _evictionNoted = false;
                _overBudgetResidueNoted = false; // Robust 2026-11-21：与 _evictionNoted 同一重置纪律
            }

            foreach (var texture in scratch)
                texture.Dispose();
        }
    }
}
