using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using AlphaFormat = Avalonia.Platform.AlphaFormat;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R3 车道（位图与像素）——2026-11-18，handoff-impeller-r3.md。
// 覆盖：按 (位图, context) 的纹理缓存（评估 B-5：旧单纹理字段让第二个窗口复用
// 第一个窗口 context 上传的纹理——GL 句柄跨上下文）、ImpellerContextLifetime.
// ContextDisposing 驱逐（R2 的事件，R3 自订阅）、内容换版后跨 context 作废、
// 位图 Dispose 清账、null context 的诚实抛。
//
// 身份语义测试全部用伪造 context/texture（FormatterServices.GetUninitializedObject，
// ImpellerContext 无公共构造器、身份测试不需要真 context）+ UploadFactoryForTests
// 接缝——零 native 调用。这还有一层含义：伪造实例的任何成员访问都会炸
// （_handle=null），所以"驱逐处理器不触碰 context 本体"（handoff-r3 §1 警告）
// 由这组测试直接作证——处理器只要碰一次 context，用例当场红。
// 真上传路径（真 GL context）在 R3TextureCacheRealContextTests，能力门控。
// ============================================================================

// 缓存 Store 与 ContextDisposing 订阅是进程级静态——同 R2 手法，关掉本集合并行。
[CollectionDefinition("R3 Serial", DisableParallelization = true)]
public sealed class R3SerialCollectionDefinition { }

[Collection("R3 Serial")]
public sealed class R3TextureCacheTests : IDisposable
{
    private static readonly Vector Dpi96 = new(96, 96);

    private static ImpellerContext FabricateContext()
        => (ImpellerContext)FormatterServices.GetUninitializedObject(typeof(ImpellerContext));

    private static ImpellerTexture FabricateTexture()
        => (ImpellerTexture)FormatterServices.GetUninitializedObject(typeof(ImpellerTexture));

    private Func<ImpellerContext, ImpellerTextureDescriptor, byte[], ImpellerTexture?>? _savedFactory;
    private int _uploads;
    private bool _failUploads;
    private readonly List<ImpellerContext> _fabricatedContexts = new();

    public R3TextureCacheTests()
    {
        _savedFactory = ImpellerBitmapBase.UploadFactoryForTests;
        ImpellerBitmapBase.UploadFactoryForTests = Upload;
    }

    public void Dispose()
    {
        ImpellerBitmapBase.UploadFactoryForTests = _savedFactory;
        // 驱逐本测试用过的伪造 context 的残余条目（多数已被位图 Dispose 清掉；
        // NotifyDisposing 对未注册 context 本来就无害——R2 已钉过）。
        foreach (var context in _fabricatedContexts)
        {
            ImpellerContextLifetime.NotifyDisposing(context);
        }
    }

    private ImpellerTexture? Upload(ImpellerContext context, ImpellerTextureDescriptor descriptor, byte[] rgba)
    {
        if (_failUploads)
        {
            return null;
        }

        _uploads++;
        return FabricateTexture();
    }

    private ImpellerContext TrackContext()
    {
        var context = FabricateContext();
        _fabricatedContexts.Add(context);
        return context;
    }

    private static ImpellerBitmapImpl ImmutableBitmap() => new(new PixelSize(2, 2), Dpi96, new byte[16]);

    // ---------- 命中与隔离 ----------

    [Fact]
    public void SameContextSameBitmap_HitsSameTextureInstance()
    {
        using var bitmap = ImmutableBitmap();
        var context = TrackContext();

        var first = bitmap.GetTexture(context);
        var second = bitmap.GetTexture(context);

        Assert.Same(first, second);
        Assert.Equal(1, _uploads); // 一次上传，第二次命中
    }

    [Fact]
    public void TwoContexts_SameBitmap_GetDistinctTextures()
    {
        // 评估 B-5 的修复本体：两个窗口（两个 context）画同一位图，各有一份
        // 纹理——绝不共享 GL 句柄。
        using var bitmap = ImmutableBitmap();
        var contextA = TrackContext();
        var contextB = TrackContext();

        var textureA = bitmap.GetTexture(contextA);
        var textureB = bitmap.GetTexture(contextB);

        Assert.NotSame(textureA, textureB);
        Assert.Equal(2, _uploads);
    }

    [Fact]
    public void TwoBitmaps_SameContext_EachCachedSeparately()
    {
        using var bitmap1 = ImmutableBitmap();
        using var bitmap2 = ImmutableBitmap();
        var context = TrackContext();

        var t1 = bitmap1.GetTexture(context);
        var t2 = bitmap2.GetTexture(context);
        Assert.NotSame(t1, t2);
        Assert.Same(t1, bitmap1.GetTexture(context));
        Assert.Same(t2, bitmap2.GetTexture(context));
        Assert.Equal(2, _uploads);
    }

    // ---------- 驱逐（ContextDisposing） ----------

    [Fact]
    public void ContextDisposing_EvictsOnlyThatContext()
    {
        using var bitmap = ImmutableBitmap();
        var contextA = TrackContext();
        var contextB = TrackContext();

        var textureA = bitmap.GetTexture(contextA);
        var textureB = bitmap.GetTexture(contextB);

        // R2 事件本体（ImpellerWindowSurface.Dispose 在 context 释放前调用它）。
        // 处理器若触碰 context 本体，伪造实例当场炸——测试即证人。
        ImpellerContextLifetime.NotifyDisposing(contextA);

        var reuploaded = bitmap.GetTexture(contextA);
        Assert.NotSame(textureA, reuploaded); // A 的条目已被驱逐 → 重传
        Assert.Same(textureB, bitmap.GetTexture(contextB)); // B 不受影响
        Assert.Equal(3, _uploads);
    }

    [Fact]
    public void ContextDisposing_EvictsAcrossAllBitmaps()
    {
        using var bitmap1 = ImmutableBitmap();
        using var bitmap2 = ImmutableBitmap();
        var contextA = TrackContext();
        var contextB = TrackContext();

        var t1 = bitmap1.GetTexture(contextA);
        var t2 = bitmap2.GetTexture(contextA);
        _ = bitmap1.GetTexture(contextB); // 另一个 context 的条目不该被波及

        ImpellerContextLifetime.NotifyDisposing(contextA);

        Assert.NotSame(t1, bitmap1.GetTexture(contextA));
        Assert.NotSame(t2, bitmap2.GetTexture(contextA));
        Assert.Equal(5, _uploads);
    }

    [Fact]
    public void UnrelatedContextDisposing_IsHarmless()
    {
        using var bitmap = ImmutableBitmap();
        var contextA = TrackContext();
        var textureA = bitmap.GetTexture(contextA);

        ImpellerContextLifetime.NotifyDisposing(TrackContext());

        Assert.Same(textureA, bitmap.GetTexture(contextA));
        Assert.Equal(1, _uploads);
    }

    // ---------- 内容换版（脏） ----------

    [Fact]
    public void DirtyContent_ReuploadsForThatContext_AndInvalidatesOtherContexts()
    {
        using var bitmap = new ImpellerWriteableBitmapImpl(new PixelSize(2, 2), Dpi96, PixelFormats.Bgra8888, AlphaFormat.Premul);
        var contextA = TrackContext();
        var contextB = TrackContext();

        var v1 = bitmap.GetTexture(contextA);

        // 写一帧 → Version 自增 → 内容换版。
        var frame = bitmap.Lock();
        Marshal.Copy(new byte[16], 0, frame.Address, 16);
        frame.Dispose();

        var v2 = bitmap.GetTexture(contextA);
        Assert.NotSame(v1, v2); // dirty → 对 A 重传

        var v2b = bitmap.GetTexture(contextB);
        Assert.NotSame(v1, v2b); // B 的旧版本条目已被 A 的重传作废 → 重传
        Assert.NotSame(v2, v2b);

        // 关键反证：B 的 miss 重传**不得**作废 A 的有效条目——否则双窗口交替
        // 画一张不可变位图会每次 miss 重传（invalidateOthers 只在 dirty 时为真）。
        Assert.Same(v2, bitmap.GetTexture(contextA));
        Assert.Equal(3, _uploads);
    }

    [Fact]
    public void ImmutableBitmap_AlternatingWindows_ReuploadsOnlyOncePerContext()
    {
        using var bitmap = ImmutableBitmap();
        var contextA = TrackContext();
        var contextB = TrackContext();

        var a = bitmap.GetTexture(contextA);
        var b = bitmap.GetTexture(contextB);
        Assert.Same(a, bitmap.GetTexture(contextA));
        Assert.Same(b, bitmap.GetTexture(contextB));
        Assert.Same(a, bitmap.GetTexture(contextA));
        Assert.Equal(2, _uploads); // 每个 context 恰好一次
    }

    // ---------- 位图 Dispose 清账 ----------

    [Fact]
    public void BitmapDispose_TakesAllEntriesAcrossContexts()
    {
        var before = ImpellerTextureCache.TrackedBitmapCount;
        var bitmap = ImmutableBitmap();
        var contextA = TrackContext();
        var contextB = TrackContext();

        _ = bitmap.GetTexture(contextA);
        _ = bitmap.GetTexture(contextB);
        Assert.Equal(before + 1, ImpellerTextureCache.TrackedBitmapCount); // 外层键=位图

        bitmap.Dispose();
        Assert.Equal(before, ImpellerTextureCache.TrackedBitmapCount); // 清账归零——条目真的被摘走了

        // fix-2（2026-11-22）：基线的末条断言"Dispose 后再取 → 重传"与健壮性
        // 车道 R-8 的 dispose 守卫直接矛盾——R-8（2026-11-21）把"Dispose 后
        // GetTexture 重新上传（复活已释放对象重新入账）"改成了确定性
        // ObjectDisposedException（对齐 Skia 契约）。"条目被摘走"的证明由上
        // 一行 TrackedBitmapCount 归零承载；本行改为钉 use-after-dispose 的
        // 诚实拒绝，绝不复活。
        Assert.Throws<ObjectDisposedException>(() => bitmap.GetTexture(contextA));
        Assert.Throws<ObjectDisposedException>(() => bitmap.GetTexture(contextB));
    }

    // ---------- 报告布局与 Lock 一致（R3 修正：Bgra8888 请求曾报 RGBA8888） ----------

    [Fact]
    public void WriteableBitmap_ReportsSourceFormat_NotInternalRgba()
    {
        // 基座（不可变位图）宿主布局恒 RGBA8888——上传目标即内部布局。
        using var immutable = ImmutableBitmap();
        Assert.Equal(PixelFormats.Rgba8888, immutable.Format);
        Assert.Equal(AlphaFormat.Premul, immutable.AlphaFormat);

        // 可写位图 Lock() 暴露的是**调用方请求的源布局**；Format/AlphaFormat 必须
        // 与之一致（Skia 的 WriteableBitmapImpl 同样把 SKBitmap.ColorType 报回来）。
        // 修复前这里恒报 RGBA8888，与 Lock().Format 矛盾，Avalonia 的
        // Bitmap.CopyPixels 的 Format != readableBitmapImpl.Format 判定会直接拒服务。
        foreach (var (format, alpha) in new[]
                 {
                     (PixelFormats.Bgra8888, AlphaFormat.Premul),
                     (PixelFormats.Rgba8888, AlphaFormat.Unpremul),
                     (PixelFormats.Rgb565, AlphaFormat.Opaque),
                 })
        {
            using var writeable = new ImpellerWriteableBitmapImpl(new PixelSize(2, 2), Dpi96, format, alpha);
            Assert.Equal(format, writeable.Format);
            Assert.Equal(alpha, writeable.AlphaFormat);
            using var frame = writeable.Lock();
            Assert.Equal(format, frame.Format); // 报告值 == Lock 暴露值
            Assert.Equal(alpha, frame.AlphaFormat);
            Assert.Equal(2 * PixelConverters.GetBytesPerPixel(format), frame.RowBytes);
        }
    }

    // ---------- null context：诚实语义 ----------

    [Fact]
    public void NullContext_Throws_AndDoesNotUpload()
    {
        using var bitmap = ImmutableBitmap();
        _ = TrackContext();

        // 没有 context 就不上传、不静默返回任何东西（handoff-r3 §2：与
        // RequireContext 的诚实抛同一语义族）。
        Assert.Throws<ArgumentNullException>(() => bitmap.GetTexture(null));
        Assert.Equal(0, _uploads);
    }

    // ---------- 上传失败：不吞异常、不清有效缓存 ----------

    [Fact]
    public void UploadFailure_Throws_AndOtherContextsCacheSurvives()
    {
        using var bitmap = ImmutableBitmap();
        var contextA = TrackContext();
        var contextB = TrackContext();
        var textureB = bitmap.GetTexture(contextB);

        // A 首次上传失败：诚实抛（不静默画空）。
        _failUploads = true;
        Assert.Throws<InvalidOperationException>(() => bitmap.GetTexture(contextA));
        _failUploads = false;

        // B 的有效条目没有被失败的上传波及。
        Assert.Same(textureB, bitmap.GetTexture(contextB));
    }
}

[Collection("R3 Serial")]
public sealed class R3TextureCacheRealContextTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    private static TestGlContextLease? TryAcquireContext()
    {
        try
        {
            // null loader = 让 Impeller 用平台默认（同 ImpellerBitmapTests 的能力门控）。
            return TestGlContextFactory.TryAcquire();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 池化真上下文上的纹理缓存命中与驱逐重传。
    /// <para><b>前提更正（L806）</b>：本用例原名
    /// <c>TwoRealContexts_IsolateTextures_AndEvictionReuploads</c>，但
    /// <see cref="TestGlContextFactory"/> 自 L756 起是租约化的进程级<b>单</b>上下文池：
    /// 两次 <c>TryAcquire</c> 返回同一个 context 实例，所以
    /// <c>Assert.NotSame(textureA, textureB)</c> 的前提从不成立（改造前后都一样）。
    /// headless 下整条走 Skip，问题一直被掩盖。单池无法验证跨上下文隔离，
    /// 本用例只验证同一 context 的缓存命中与 <c>NotifyDisposing</c> 驱逐后的重传；
    /// 跨上下文隔离的覆盖缺口登记在 L806 车道报告（tools/lanes/2026-12-18/
    /// L806-impeller-gl-serial/REPORT.md），不在这里假装证到。
    /// </para>
    /// </summary>
    [Fact]
    public void PooledRealContext_CachesTexture_AndEvictionReuploads()
    {
        using var keepA = TryAcquireContext();
        Assert.SkipUnless(keepA is not null, "本机无法创建 Impeller OpenGLES 上下文（headless/无 EGL）——真上传路径不可验证");
        using var keepB = TryAcquireContext();
        Assert.SkipUnless(keepB is not null, "第二条租约获取失败——池语义不可验证");

        var contextA = keepA!.Context;
        var contextB = keepB!.Context;
        // 单上下文池：两条租约指向同一实例。这是被测语义的**前提**，不是隔离证据。
        Assert.Same(contextA, contextB);

        using var bitmap = new ImpellerBitmapImpl(new PixelSize(2, 2), Dpi96, new byte[16]);

        var textureA = bitmap.GetTexture(contextA);
        Assert.Same(textureA, bitmap.GetTexture(contextB)); // 同一 context → 缓存命中

        // 事件驱动的驱逐对真纹理同样生效（这里顺带走了真 TextureRelease：
        // 事件先于 context 释放触发，此刻 context 还活着，refcount 释放安全）。
        // 池化 context 在进程内不释放，本调用只测试驱逐接缝。
        ImpellerContextLifetime.NotifyDisposing(contextA);
        var reuploaded = bitmap.GetTexture(contextA);
        Assert.NotSame(textureA, reuploaded);
    }

    /// <summary>
    /// 跨上下文隔离（L823 重启 L806 §5.1 登记 1 的用例）：
    /// <see cref="OwnedGlContextFactory"/> 的每条租约独占一个 ImpellerContext，
    /// 于是「同一张位图在两个 context 下各有一份纹理、驱逐互不牵连」第一次
    /// 有了可断言的前提。
    /// <para>能力门控：headless/无 EGL 时整条 Skip；同一线程建不出第二个
    /// GLES context 时也 Skip（reactor 的 EGL current 语义是未证边界，不假装）。
    /// 真值边界：断言的是实例身份与缓存记账，不是 GPU 像素回读（impeller.h
    /// 没有这条 C API）；两个 context 的底层 EGL current 是否真的按 context
    /// 切换仍属残余未知（见 L823 车道报告 §5）。</para>
    /// </summary>
    [Fact]
    public void OwnedRealContexts_IsolateTextures_AndEvictionReuploads()
    {
        using var keepA = OwnedGlContextFactory.Shared.TryAcquire();
        Assert.SkipUnless(keepA is not null,
            "本机无法创建 Impeller OpenGLES 上下文（headless/无 EGL）——跨上下文隔离不可验证");
        using var keepB = OwnedGlContextFactory.Shared.TryAcquire();
        Assert.SkipUnless(keepB is not null,
            "同一线程建不出第二个 owned Impeller GLES 上下文（reactor 的 EGL current 语义不支持多 context）");

        var contextA = keepA!.Context;
        var contextB = keepB!.Context;
        // owned 工厂的核心承诺：两条租约不是同一个实例（单池时代这条从不成立）。
        Assert.NotSame(contextA, contextB);

        using var bitmap = new ImpellerBitmapImpl(new PixelSize(2, 2), Dpi96, new byte[16]);

        ImpellerTexture textureA;
        ImpellerTexture textureB;
        try
        {
            textureA = bitmap.GetTexture(contextA);
            textureB = bitmap.GetTexture(contextB);
        }
        catch (Exception ex)
        {
            Assert.Skip($"多上下文纹理上传在当前平台不可用：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        // 跨 context 必然两份（缓存键含 context 身份）。
        Assert.NotSame(textureA, textureB);
        // 两个 GL 名字都已惰性创建（0 = impeller.h 声明的合法惰性状态 → Skip，
        // 不把"没有 current 上下文"误报成隔离失败）。
        Assert.SkipWhen(textureA.GetOpenGLHandle() == 0 || textureB.GetOpenGLHandle() == 0,
            "纹理已创建但 OpenGL 句柄惰性创建失败（线程上无可用 GL 上下文）——impeller.h 声明的合法状态");

        // 各自的 (位图, context) 条目独立命中。
        Assert.Same(textureA, bitmap.GetTexture(contextA));
        Assert.Same(textureB, bitmap.GetTexture(contextB));

        // 驱逐只清 A：B 的条目不受影响（R2 事件按 context 身份记账）。
        ImpellerContextLifetime.NotifyDisposing(contextA);
        var reuploadedA = bitmap.GetTexture(contextA);
        Assert.NotSame(textureA, reuploadedA);
        Assert.Same(textureB, bitmap.GetTexture(contextB));
    }
}
