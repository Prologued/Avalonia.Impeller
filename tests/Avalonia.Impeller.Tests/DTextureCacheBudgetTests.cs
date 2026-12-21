using System.Runtime.Serialization;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// 车道 D（2026-11-20）——D-5：纹理缓存内存预算。
//
// 判据（任务书验收 #4）：超限插入触发驱逐、字节账守恒、context 死亡驱逐
// 不因预算短路。身份语义全部用 R3 手法：FormatterServices 伪造 context/
// texture + UploadFactoryForTests 接缝——零 native 调用（伪造实例碰一下
// native 成员就炸，所以"驱逐路径不触碰 context 本体"继续由这组测试作证）。
//
// 预算用 BudgetBytesOverrideForTests 钉到几十字节量级（2×2 位图 = 16 字节/
// 条目），断言不靠 GC、不靠计时。
//
// **必须挂在 "R3 Serial" 同一集合**：缓存（含预算覆盖与 UploadFactoryForTests）
// 是进程级静态，独立集合会与 R3 的缓存用例并行互踩——他们的命中/隔离断言会
// 被我们的小预算驱逐，我们的字节账会被他们的插入污染。
// ============================================================================

[Collection("R3 Serial")]
public sealed class DTextureCacheBudgetTests : IDisposable
{
    private static readonly Vector Dpi96 = new(96, 96);

    private static ImpellerContext FabricateContext()
        => (ImpellerContext)FormatterServices.GetUninitializedObject(typeof(ImpellerContext));

    private static ImpellerTexture FabricateTexture()
        => (ImpellerTexture)FormatterServices.GetUninitializedObject(typeof(ImpellerTexture));

    private Func<ImpellerContext, ImpellerTextureDescriptor, byte[], ImpellerTexture?>? _savedFactory;
    private readonly List<ImpellerContext> _fabricatedContexts = new();
    private readonly List<ImpellerBitmapImpl> _bitmaps = new();
    private long? _savedBudget;

    public DTextureCacheBudgetTests()
    {
        _savedFactory = ImpellerBitmapBase.UploadFactoryForTests;
        _savedBudget = ImpellerTextureCache.BudgetBytesOverrideForTests;
        ImpellerBitmapBase.UploadFactoryForTests = static (_, _, _) => FabricateTexture();
    }

    public void Dispose()
    {
        ImpellerBitmapBase.UploadFactoryForTests = _savedFactory;
        ImpellerTextureCache.BudgetBytesOverrideForTests = _savedBudget;
        foreach (var bitmap in _bitmaps)
            bitmap.Dispose();
        foreach (var context in _fabricatedContexts)
            ImpellerContextLifetime.NotifyDisposing(context);
    }

    private ImpellerContext TrackContext()
    {
        var context = FabricateContext();
        _fabricatedContexts.Add(context);
        return context;
    }

    private ImpellerBitmapImpl Bitmap(int w, int h)
    {
        var bitmap = new ImpellerBitmapImpl(new PixelSize(w, h), Dpi96, new byte[checked(w * h * 4)]);
        _bitmaps.Add(bitmap);
        return bitmap;
    }

    [Fact]
    public void LedgerTracksUploadedBytes_Exactly()
    {
        using var _ = new BudgetScope(0); // 关闭预算，纯记账
        var context = TrackContext();
        var small = Bitmap(2, 2); // 16 B
        var large = Bitmap(4, 4); // 64 B

        small.GetTexture(context);
        large.GetTexture(context);

        Assert.Equal(16 + 64, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(2, ImpellerTextureCache.TrackedSlotCount);
    }

    [Fact]
    public void BitmapDispose_TakesItsBytesOutOfTheLedger()
    {
        using var _ = new BudgetScope(0);
        var context = TrackContext();
        var bitmap = Bitmap(4, 4);
        bitmap.GetTexture(context);
        Assert.Equal(64, ImpellerTextureCache.TrackedBytes);

        bitmap.Dispose();
        Assert.Equal(0, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(0, ImpellerTextureCache.TrackedSlotCount);
    }

    [Fact]
    public void ContextDispose_TakesItsEntriesOutOfTheLedger_EvenWhileOverBudget()
    {
        // 任务书验收 #4 的"context 死亡驱逐不因预算短路"：预算压到 0（永远超限）
        // 时 context 死亡事件仍必须清干净——预算是驱逐的**加**路径，不是失效
        // 路径的闸门。
        using var _ = new BudgetScope(1);
        var context = TrackContext();
        var bitmap = Bitmap(4, 4);
        bitmap.GetTexture(context);
        Assert.True(ImpellerTextureCache.TrackedBytes > 1); // 已超限

        ImpellerContextLifetime.NotifyDisposing(context);

        Assert.Equal(0, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(0, ImpellerTextureCache.TrackedSlotCount);
        // 位图条目整体消失（空表不占账）。
        Assert.Equal(0, ImpellerTextureCache.TrackedBitmapCount);
    }

    [Fact]
    public void OverBudgetInsert_EvictsOldestFirst()
    {
        // 预算 48 B：A(16) + B(64) 超限 → B 存入时把最旧的 A 驱逐（B 受保护）。
        using var _ = new BudgetScope(48);
        var context = TrackContext();
        var a = Bitmap(2, 2);
        var b = Bitmap(4, 4);

        a.GetTexture(context);
        Assert.Equal(16, ImpellerTextureCache.TrackedBytes); // 未超限，无驱逐

        b.GetTexture(context);
        Assert.Equal(64, ImpellerTextureCache.TrackedBytes); // 只剩 B
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);

        // A 被驱逐 → 下次取用必须重传（miss→新上传）；这次受保护的是 A，
        // 最旧的 B 被挤出去（16 ≤ 48，账面回到只有 A）。
        var aAgain = a.GetTexture(context);
        Assert.NotNull(aAgain);
        Assert.Equal(16, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);
    }

    [Fact]
    public void EvictedBitmap_ReuploadsOnNextDraw()
    {
        // 不变量（诚实版）：**被驱逐的条目下次取用必须重传**（不能静默返回
        // 已 Dispose 的纹理），且每次重传后账面守恒。
        // 旧版还断言"幸存者零上传"，但在预算只够装一条的设定下，任何重传都会
        // 把幸存者挤出去（LRU 语义），那条断言在正确实现下不可能成立——已删。
        // 幸存者命中的证据在 OverBudgetInsert_EvictsOldestFirst 里（预算内多槽位）。
        using var _ = new BudgetScope(48);
        var context = TrackContext();
        var a = Bitmap(2, 2); // 16 B
        var b = Bitmap(3, 3); // 36 B

        a.GetTexture(context);
        b.GetTexture(context); // 52 > 48 → 驱逐 a，B 留下（36 ≤ 48）
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);
        Assert.Equal(36, ImpellerTextureCache.TrackedBytes);

        var uploads = 0;
        ImpellerBitmapBase.UploadFactoryForTests = (_, _, _) =>
        {
            uploads++;
            return FabricateTexture();
        };

        // 被驱逐者再取用 = 一次真重传（不是"吃到已死的纹理"）。
        var aAgain = a.GetTexture(context);
        Assert.NotNull(aAgain);
        Assert.Equal(1, uploads);
        // 重传后 A(16) + B(36) = 52 > 48，LRU 踢最旧的 B —— 账面重新守恒到 16。
        Assert.Equal(16, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);
    }

    [Fact]
    public void FreshInsertIsProtectedFromItsOwnEviction()
    {
        // 预算 1 B：任何插入都超限，但刚存入的条目必须活下来（否则缓存自毁）。
        using var _ = new BudgetScope(1);
        var context = TrackContext();
        var bitmap = Bitmap(2, 2);

        var stored = bitmap.GetTexture(context);
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);
        Assert.Same(stored, bitmap.GetTexture(context)); // 新条目在，且命中
    }

    [Fact]
    public void Reconcile_RemovesDeadBitmapBookkeeping()
    {
        // 模拟 CWT 的 GC 蒸发路径：位图无 Dispose 地脱手（真实场景 = GC），
        // 增量账还挂着它的字节；对账后归零。预算给个大值（ReconcileForTests
        // 借道驱逐收集的"只对账"路径，预算 ≤0 时会早退）。
        using var _ = new BudgetScope(1L << 30);
        var context = TrackContext();
        var orphan = new ImpellerBitmapImpl(new PixelSize(4, 4), Dpi96, new byte[64]); // 不进 _bitmaps：不 Dispose
        var keepTextureAlive = orphan.GetTexture(context); // 强引用钉住 fabricated texture（别让它的 finalizer 在测试里乱跑）
        Assert.Equal(64, ImpellerTextureCache.TrackedBytes);
        var probe = new WeakReference(orphan);

        // 脱手 + 强制收割（CWT 条目随键死亡；weakref 槽位同理）。
        orphan = null!;
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        // debug 构建的生命周期延长可能让对象多活一拍——不可观测就诚实跳过，
        // 不硬造判据（SkipUnless 纪律）。
        Assert.SkipUnless(!probe.IsAlive, "本机 GC 未能立刻回收孤儿位图（debug 生命周期延长）——对账判据不可观测");

        ImpellerTextureCache.ReconcileForTests();
        Assert.Equal(0, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(0, ImpellerTextureCache.TrackedSlotCount);
        GC.KeepAlive(keepTextureAlive);
    }

    [Fact]
    public void EstimateTextureBytes_MatchesUploadDescriptor()
    {
        // 字节估计不是近似——上传描述符就是位图尺寸的 RGBA8888（同源算术）。
        Assert.Equal(16, ImpellerTextureCache.EstimateTextureBytes(Bitmap(2, 2)));
        Assert.Equal(64, ImpellerTextureCache.EstimateTextureBytes(Bitmap(4, 4)));
    }

    /// <summary>RAII 式预算覆盖（Dispose 还原——本类的 Dispose 再还原外层）。</summary>
    private sealed class BudgetScope : IDisposable
    {
        public BudgetScope(long bytes) => ImpellerTextureCache.BudgetBytesOverrideForTests = bytes;
        public void Dispose() => ImpellerTextureCache.BudgetBytesOverrideForTests = null;
    }
}
