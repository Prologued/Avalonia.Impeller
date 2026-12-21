using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Media;

/// <summary>
/// Impeller 位图公共基座（Lane I2）：像素常驻宿主内存（钉住的 managed RGBA8888 预乘
/// 缓冲），按需经 <c>ImpellerContext.TextureCreateWithContentsNew</c> 上传为
/// <c>kImpellerPixelFormatRGBA8888</c> 纹理，内容变脏（Version 变化）后重传。
///
/// 纹理缓存（Lane R3，handoff-impeller-r3.md）：按 <c>(位图, context)</c> 记账于
/// <see cref="ImpellerTextureCache"/>（评估 B-5 的修复——旧实现是单纹理字段，第二个
/// 窗口会复用第一个窗口 context 上传的纹理，GL 句柄跨上下文）。同一 context 同一位图
/// 命中即复用；context 死亡时 <see cref="ImpellerContextLifetime.ContextDisposing"/>
/// 事件把该 context 名下的条目全部驱逐（缓存模块自订阅，本类无感）；位图 Dispose
/// 清掉自己名下全部条目；内容换版（dirty）后重传并作废其余 context 的旧纹理。
///
/// 真值边界：Impeller C API **没有 GPU 回读**——所以 IReadableBitmapImpl.Lock()
/// 只能回读宿主侧像素副本（这正是本类保留 RGBA 拷贝的原因，内存代价已在注释承认）。
/// 上传映射 NImpeller 3.50.0.1 只有 RGBA8888 一种格式；impeller.h 对无 release
/// callback 的 mapping 承诺「需要后台传输时会先做一份急拷贝」，因此
/// ImpellerUnmanagedMemory 在 TextureCreateWithContentsNew 返回后即可释放（本类如此做）。
/// </summary>
internal abstract class ImpellerBitmapBase : IBitmapImpl, IReadableBitmapImpl
{
    private readonly object _gate = new();
    private byte[]? _rgba;
    private GCHandle _rgbaPin;
    private bool _textureDirty = true;

    /// <summary>Robust（2026-11-21）：Dispose 之后的诚实拒绝。基线上 Dispose 后
    /// GetTexture 会**重新上传**（复活纹理）、GetPinnedRgba 会重建并重新钉住
    /// RGBA、可写位图的 Lock 会对已 Free 的 GCHandle 调 AddrOfPinnedObject
    /// （未定义行为）——都是"用已释放对象"被吞成别的形状。Avalonia 契约上
    /// use-after-dispose 本就是调用方 bug，Skia 侧也抛 ObjectDisposedException；
    /// 这里对齐：确定性路径一律点名抛，而不是 UB 或静默复活。</summary>
    private bool _disposed;

    /// <summary>子类可用的 dispose 守卫（基类 Dispose 置位）。</summary>
    protected void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>
    /// 测试接缝（Lane R3）：替换真实上传路径（null = 生产路径，走
    /// TextureCreateWithContentsNew）。身份语义测试用伪造 context/texture 零
    /// native 调用；真上传路径另有 capability-gated 用例。
    /// </summary>
    internal static Func<ImpellerContext, ImpellerTextureDescriptor, byte[], ImpellerTexture?>? UploadFactoryForTests;

    protected ImpellerBitmapBase(PixelSize size, Vector dpi)
    {
        PixelSize = size;
        Dpi = dpi;
    }

    public PixelSize PixelSize { get; }

    public Vector Dpi { get; }

    /// <summary>
    /// 宿主像素布局（即 <see cref="Lock"/> 暴露给调用方的布局）。基座默认
    /// RGBA8888——本后端内部布局与纹理上传目标；可写子类覆写为**调用方请求的源
    /// 格式**，因为它 Lock() 出来的 framebuffer 就是源布局。否则
    /// <c>WriteableBitmap.Format</c> 与 <c>Lock().Format</c> 会互相矛盾
    /// （R3 修正：此前无论请求 Bgra8888 都报 RGBA8888）。
    /// </summary>
    public virtual PixelFormat? Format => PixelFormats.Rgba8888;

    /// <summary>Impeller 合成按预乘消费纹理，宿主副本保持预乘以与 GPU 一致。</summary>
    public virtual AlphaFormat? AlphaFormat => Avalonia.Platform.AlphaFormat.Premul;

    /// <summary>内容版本：不可变位图恒 1；可写位图每次帧解锁自增（与 Skia 实现一致）。</summary>
    public abstract int Version { get; }

    protected object Gate => _gate;

    /// <summary>子类把当前像素内容物化为紧密排列的 RGBA8888 预乘数组。</summary>
    protected abstract byte[] BuildRgba8888Premultiplied();

    /// <summary>内容已变（可写位图帧解锁后调用），纹理与 RGBA 暂存作废。</summary>
    protected void MarkDirty()
    {
        lock (_gate)
        {
            _textureDirty = true;
            _rgba = null;
            UnpinRgba();
        }
    }

    /// <summary>取（或重建）宿主 RGBA 像素并钉住；返回可回读的 IntPtr（顶行优先）。</summary>
    protected IntPtr GetPinnedRgba(out byte[] pixels)
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            _rgba ??= BuildRgba8888Premultiplied();
            if (_rgbaPin.IsAllocated)
            {
                pixels = _rgba;
                return _rgbaPin.AddrOfPinnedObject();
            }

            pixels = _rgba;
            _rgbaPin = GCHandle.Alloc(_rgba, GCHandleType.Pinned);
            return _rgbaPin.AddrOfPinnedObject();
        }
    }

    /// <summary>
    /// 取（或按脏标记重传）GPU 纹理。线程安全（与 Skia 的 lock+lazy snapshot 语义对齐）。
    /// 缓存键是 (本位图, <paramref name="context"/>)——同一 context 命中即复用；
    /// null context 诚实抛（没有 context 不上传、不静默返回任何东西）。
    /// 返回的纹理归本实例所有，调用方不得 Dispose。
    /// <para>
    ///     脏区增量上传是 **C SDK 硬边界**，不是省掉的优化：NImpeller 3.50.0.1 的
    ///     <c>ImpellerTexture</c> 只暴露 <c>GetOpenGLHandle</c> /
    ///     <c>ColorSourceCreateImageNew</c> / <c>Dispose</c>（nimpeller-members.txt
    ///     实证），没有 Update / UpdateRect / 子矩形上传；唯一的 CPU→GPU 入口是
    ///     <c>TextureCreateWithContentsNew</c>（整张建纹理）。所以可写位图帧解锁后
    ///     走"版本自增 → 下次取用时整张重传"，粒度为**整图**。Avalonia 12.1.1 的
    ///     <c>IWriteableBitmapImpl</c> 本身也只暴露 <c>Lock()</c>（无 DirtyRect），
    ///     即便 SDK 支持子矩形也没有脏区信息可传。
    /// </para>
    /// </summary>
    public ImpellerTexture GetTexture(ImpellerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ThrowIfDisposed(); // Robust 2026-11-21：Dispose 后不再静默复活上传
        lock (_gate)
        {
            // 命中条件：内容没脏 且 (本位图, 本 context) 有缓存条目。别的 context
            // 的条目与本调用无关（每个窗口 context 各有一份自己的纹理）。
            if (!_textureDirty && ImpellerTextureCache.TryGet(this, context, out var cached))
            {
                return cached;
            }

            _rgba ??= BuildRgba8888Premultiplied();
            var descriptor = new ImpellerTextureDescriptor
            {
                Pixel_format = ImpellerPixelFormat.kImpellerPixelFormatRGBA8888,
                Size = new ImpellerISize(PixelSize.Width, PixelSize.Height),
                Mip_count = 1,
            };

            var texture = Upload(context, descriptor, _rgba);
            if (texture is null)
            {
                throw new InvalidOperationException(
                    $"Impeller 纹理上传失败（{PixelSize.Width}x{PixelSize.Height} RGBA8888）");
            }

            // 记账。内容换版（_textureDirty）时作废其余 context 的旧纹理（它们
            // 已经不是当前内容）；单纯 miss 时别的 context 的有效纹理原样保留，
            // 否则双窗口交替画一张不可变位图会每次 miss 重传。
            foreach (var stale in ImpellerTextureCache.Replace(this, context, texture, invalidateOthers: _textureDirty))
            {
                stale.Dispose();
            }

            _textureDirty = false;
            return texture;
        }
    }

    /// <summary>真实上传路径；<see cref="UploadFactoryForTests"/> 可替换（测试接缝）。</summary>
    private static ImpellerTexture? Upload(ImpellerContext context, ImpellerTextureDescriptor descriptor, byte[] rgba)
    {
        var factory = UploadFactoryForTests;
        if (factory is not null)
        {
            return factory(context, descriptor, rgba);
        }

        // impeller.h：无 release callback 的 mapping 在需要后台传输时由 Impeller
        // 先做急拷贝，因此创建调用返回后即可释放我们的临时拷贝。
        using var contents = new ImpellerUnmanagedMemory(rgba);
        return context.TextureCreateWithContentsNew(descriptor, contents);
    }

    /// <summary>取当前内容的 RGBA 预乘快照（副本）——ResizeBitmap 等像素级消费用。</summary>
    public byte[] GetRgbaSnapshot()
    {
        GetPinnedRgba(out var pixels);
        return (byte[])pixels.Clone();
    }

    /// <summary>供绘制端判断位图是否为本后端所有（DrawBitmap 的类型门）。</summary>
    public static bool IsImpellerBitmap(IBitmapImpl bitmap) => bitmap is ImpellerBitmapBase;

    /// <summary>
    /// 不可变回读：暴露钉住的 RGBA 暂存（帧 Dispose 不产生任何副作用）。
    /// 可写子类覆写为源格式可写 framebuffer。
    /// </summary>
    public virtual ILockedFramebuffer Lock()
    {
        ThrowIfDisposed(); // GetPinnedRgba 也有守卫；这里让不可变 Lock 也点名
        var ptr = GetPinnedRgba(out _);
        return new ImpellerFramebuffer(
            ptr,
            PixelSize,
            PixelSize.Width * PixelConverters.Rgba8888BytesPerPixel,
            Dpi,
            PixelFormats.Rgba8888,
            Avalonia.Platform.AlphaFormat.Premul,
            onDispose: null);
    }

    /// <summary>
    /// 无损 PNG 编码（见 <see cref="ImpellerPngEncoder"/>）。Jpeg 选项被拒绝——
    /// 本后端没有有损编码路径，静默降级成 PNG 会骗人。
    /// </summary>
    public void Save(Stream stream, BitmapEncoderOptions? options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ThrowIfDisposed(); // Robust 2026-11-21：与 GetPinnedRgba 同一守卫
        if (options is JpegBitmapEncoderOptions)
        {
            throw new NotSupportedException("Avalonia.Impeller 目前只提供无损 PNG 编码（不引入 SkiaSharp/System.Drawing 依赖）；JPEG 选项被显式拒绝");
        }

        var level = options is PngBitmapEncoderOptions png ? png.CompressionLevel : System.IO.Compression.CompressionLevel.Optimal;
        GetPinnedRgba(out var pixels);
        ImpellerPngEncoder.Encode(stream, pixels, PixelSize.Width, PixelSize.Height, level);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true; // Robust 2026-11-21：锁内置位，Dispose 与读取方在 _gate 上互斥
            // 清掉本位图名下所有 context 的缓存纹理（锁外 Dispose——缓存已在
            // TakeAll 里摘除条目；native 释放是 refcount 递减，快且无重入）。
            foreach (var texture in ImpellerTextureCache.TakeAll(this))
            {
                texture.Dispose();
            }

            _textureDirty = true;
            _rgba = null;
            UnpinRgba();
            DisposeCore();
        }
    }

    protected virtual void DisposeCore()
    {
    }

    private void UnpinRgba()
    {
        if (_rgbaPin.IsAllocated)
        {
            _rgbaPin.Free();
        }
    }
}

/// <summary>
/// 不可变位图（Avalonia 12.1.1 中 LoadBitmap 的返回契约是 IBitmapImpl——
/// Avalonia 11 的 IImmutableBitmapImpl 已移除，这是对 Avalonia.Base 12.1.1
/// lib 程序集的反射真值）。构造后像素固定，Version 恒 1。
/// </summary>
internal sealed class ImpellerBitmapImpl : ImpellerBitmapBase
{
    private readonly byte[] _pixels;

    /// <param name="pixels">紧密排列 RGBA8888 预乘像素（长度 width*height*4）。</param>
    public ImpellerBitmapImpl(PixelSize size, Vector dpi, byte[] pixels)
        : base(size, dpi)
    {
        if (pixels.Length != checked(size.Width * (long)size.Height * PixelConverters.Rgba8888BytesPerPixel))
        {
            throw new ArgumentException("像素长度必须等于 width * height * 4（紧密排列 RGBA8888）", nameof(pixels));
        }

        _pixels = pixels;
    }

    /// <summary>
    /// 从任意受支持格式 + stride 的宿主内存构造（对应
    /// IPlatformRenderInterface.LoadBitmap(format, alphaFormat, data, size, dpi, stride)）。
    /// </summary>
    public ImpellerBitmapImpl(PixelSize size, Vector dpi, IntPtr data, int stride, PixelFormat format, AlphaFormat alphaFormat)
        : base(size, dpi)
    {
        if (!PixelConverters.IsSupported(format))
        {
            throw new NotSupportedException($"Avalonia.Impeller 不支持的像素格式：{format}");
        }

        var bpp = PixelConverters.GetBytesPerPixel(format);
        if (stride < size.Width * bpp)
        {
            throw new ArgumentException($"stride（{stride}）小于一行所需（{size.Width * bpp}）", nameof(stride));
        }

        // 不用 unsafe：整块拷进 managed 再转换（多一次宿主拷贝，换 csproj 不开 AllowUnsafeBlocks）。
        var totalLength = checked((int)((size.Height - 1) * (long)stride + size.Width * (long)bpp));
        var source = new byte[totalLength];
        System.Runtime.InteropServices.Marshal.Copy(data, source, 0, totalLength);
        _pixels = PixelConverters.ToRgba8888Premultiplied(source, stride, size.Width, size.Height, format, alphaFormat);
    }

    public override int Version => 1;

    protected override byte[] BuildRgba8888Premultiplied() => _pixels;

    protected override void DisposeCore()
    {
    }
}

/// <summary>ILockedFramebuffer 的最小实现：Address/行距/格式 + 可选帧解锁回调。</summary>
internal sealed class ImpellerFramebuffer : ILockedFramebuffer
{
    private Action? _onDispose;

    public ImpellerFramebuffer(IntPtr address, PixelSize size, int rowBytes, Vector dpi, PixelFormat format, AlphaFormat alphaFormat, Action? onDispose)
    {
        Address = address;
        Size = size;
        RowBytes = rowBytes;
        Dpi = dpi;
        Format = format;
        AlphaFormat = alphaFormat;
        _onDispose = onDispose;
    }

    public IntPtr Address { get; }

    public PixelSize Size { get; }

    public int RowBytes { get; }

    public Vector Dpi { get; }

    public PixelFormat Format { get; }

    public AlphaFormat AlphaFormat { get; }

    /// <summary>幂等：重复 Dispose 不再触发帧解锁（对齐 Skia BitmapFramebuffer
    /// 置空父引用的语义——否则 Monitor.Exit 会多退一次、Version 会多自增）。</summary>
    public void Dispose()
    {
        var callback = _onDispose;
        _onDispose = null;
        callback?.Invoke();
    }
}
