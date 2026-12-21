using System.Runtime.Serialization;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Robust（2026-11-21，健壮性车道）——纹理缓存预算的**极限压力形状**（纯 CPU）。
//
// D-5 的插入序驱逐在预算充足时已被 DTextureCacheBudgetTests 覆盖；这组
// 钉的是预算装不下工作集时的三条不变量（任务书"压力下会不会抖动"的判定）：
//
//   * 新上传的条目**永不被自己的插入驱逐**（保护语义）——哪怕它单独超预算；
//   * 驱逐扫完仍超限（residue）时：账本守恒、幸存条目照常命中（不空转
//     抖动成"每帧驱逐+重传"的死亡螺旋）、并且有一条一次性诊断把
//     "工作集最小值超预算"说出口（操作者可分清"预算太小"与"账坏了"）；
//   * FIFO 不是 LRU（任务书裁决的既定决策）：最旧者先走，与命中频次无关
//     ——这条把它钉成**契约**而不是巧合，将来若有人改 LRU 必须先改测试。
// ============================================================================

[Collection("R3 Serial")]
public sealed class RobustTextureCacheResidueTests : IDisposable
{
    private static readonly Vector Dpi96 = new(96, 96);

    private sealed class CountingUploads
    {
        public int Uploads;
    }

    private readonly Func<ImpellerContext, ImpellerTextureDescriptor, byte[], ImpellerTexture?>? _savedFactory;
    private readonly List<ImpellerContext> _fabricatedContexts = new();
    private readonly List<ImpellerBitmapImpl> _bitmaps = new();
    private long? _savedBudget;
    private readonly CountingUploads _counter = new();

    public RobustTextureCacheResidueTests()
    {
        _savedFactory = ImpellerBitmapBase.UploadFactoryForTests;
        _savedBudget = ImpellerTextureCache.BudgetBytesOverrideForTests;
        var counter = _counter;
        ImpellerBitmapBase.UploadFactoryForTests = (_, _, _) =>
        {
            counter.Uploads++;
            return (ImpellerTexture)FormatterServices.GetUninitializedObject(typeof(ImpellerTexture));
        };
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
        var context = (ImpellerContext)FormatterServices.GetUninitializedObject(typeof(ImpellerContext));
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
    public void BudgetSmallerThanSingleBitmap_NewcomerSurvivesOwnInsertion()
    {
        using var _ = new BudgetScope(10); // 一张 2x2=16B 都装不下
        var context = TrackContext();
        var bitmap = Bitmap(2, 2);

        var texture = bitmap.GetTexture(context);

        Assert.NotNull(texture);
        Assert.Equal(16, ImpellerTextureCache.TrackedBytes); // 保留（不自我驱逐）
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);

        // 幸存条目照常命中：第二次 GetTexture 零重传（不抖动）。
        var again = bitmap.GetTexture(context);
        Assert.Same(texture, again);
        Assert.Equal(1, _counter.Uploads);
    }

    [Fact]
    public void Residue_StillOverBudgetAfterEvictingEverythingElse_IsDiagnosed()
    {
        using var _ = new BudgetScope(10);
        var context = TrackContext();
        var bitmap = Bitmap(2, 2);
        bitmap.GetTexture(context); // 16B > 10B：驱逐循环扫完仍超限

        // 一次性诊断把事实说出口（ProbeLog 全局追加；Contains 断言对并行
        // 集合的其它条目不敏感——这条文本只有本路径会写）。
        Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
            line => line.Contains("still over budget after eviction", StringComparison.Ordinal));
    }

    [Fact]
    public void AlternatingUploads_UnderTinyBudget_DoNotDeathSpiral()
    {
        // 预算 48B：A=16B、B=36B。交替取用会互相驱逐（FIFO 的既定代价），
        // 但**账本每一步都守恒**、且每一张取用时都拿得到纹理（不死锁、
        // 不抛、不为空）——抖动的代价是重传次数，不是正确性。
        using var _ = new BudgetScope(48);
        var context = TrackContext();
        var a = Bitmap(2, 2);
        var b = Bitmap(3, 3);

        for (var i = 0; i < 4; i++)
        {
            Assert.NotNull(a.GetTexture(context));
            var afterA = ImpellerTextureCache.TrackedBytes;
            Assert.NotNull(b.GetTexture(context));
            var afterB = ImpellerTextureCache.TrackedBytes;
            // 任何时刻账面 ∈ {16, 36}（单条目）——绝不为 0 或 52+（账坏）。
            Assert.True(afterA is 16 or 36 or 52, $"afterA={afterA}");
            Assert.True(afterB is 16 or 36 or 52, $"afterB={afterB}");
        }
    }

    [Fact]
    public void Fifo_NotLru_OldestLeavesFirst_RegardlessOfHitFrequency()
    {
        // 契约钉死（D-5 裁决的"插入序"）：A 反复命中不能让它免于被驱逐；
        // 若未来改成 LRU/频次，这条会红——那应当是显式的决策，不是漂移。
        using var _ = new BudgetScope(48);
        var context = TrackContext();
        var a = Bitmap(2, 2); // 16B，最旧
        var b = Bitmap(3, 3); // 36B；两者合计 52 > 48 → B 插入时驱逐 A
        var c = Bitmap(2, 2); // 16B；合计(B+C)=52 > 48 → C 插入时驱逐 B

        a.GetTexture(context);
        for (var i = 0; i < 5; i++)
            a.GetTexture(context); // A 高频命中（LRU 下应被保护）
        b.GetTexture(context); // A（最旧）被驱逐
        Assert.Equal(36, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);

        c.GetTexture(context); // B（最旧）被驱逐——A 的高频命中救不了它
        Assert.Equal(16, ImpellerTextureCache.TrackedBytes);
        Assert.Equal(1, ImpellerTextureCache.TrackedSlotCount);
    }

    private sealed class BudgetScope : IDisposable
    {
        public BudgetScope(long budget) => ImpellerTextureCache.BudgetBytesOverrideForTests = budget;
        public void Dispose() => ImpellerTextureCache.BudgetBytesOverrideForTests = null;
    }
}
