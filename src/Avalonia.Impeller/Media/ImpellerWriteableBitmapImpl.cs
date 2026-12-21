using Avalonia;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Media;

/// <summary>
/// 可写位图（Lane I2）。语义对齐 Avalonia.Skia 12.1.1 的 WriteableBitmapImpl（decompiled 真值）：
///
/// - 宿主内存保存**调用方请求的原生格式**（如 Bgra8888），Lock() 暴露该布局的可写
///   framebuffer（Address=钉住数组、RowBytes=width*bpp）；
/// - 帧解锁（framebuffer.Dispose）→ <c>Version++</c> 并标脏（Skia：NotifyPixelsChanged +
///   _imageValid=false 的对应物）；
/// - 纹理在下次取用时才重传（lazy snapshot，Skia 在 Draw 里 GetSnapshot 的对应物）：
///   原格式 → RGBA8888 预乘（PixelConverters）→ TextureCreateWithContentsNew；
/// - 重入 Lock 阻塞在监视器上（Skia 用 Monitor.Enter(parent._lock)，同样阻塞）。
///
/// 注：Avalonia 12.1.1 的 IWriteableBitmapImpl **没有** DrawAnimationFrame/额外的
/// Flush 成员（反射真值），「写完一帧」的唯一信号就是 framebuffer Dispose。
/// 内存代价：源格式缓冲 + 上传时重建的 RGBA 暂存（转换产物）同时存在。
/// </summary>
internal sealed class ImpellerWriteableBitmapImpl : ImpellerBitmapBase, IWriteableBitmapImpl
{
    private readonly byte[] _source;
    private readonly System.Runtime.InteropServices.GCHandle _sourcePin;
    private readonly PixelFormat _sourceFormat;
    private readonly AlphaFormat _sourceAlphaFormat;
    private readonly int _sourceStride;
    private int _version = 1;

    public ImpellerWriteableBitmapImpl(PixelSize size, Vector dpi, PixelFormat format, AlphaFormat alphaFormat)
        : this(size, dpi, format, alphaFormat,
            new byte[checked(size.Height * (long)(size.Width * PixelConverters.GetBytesPerPixel(format)))])
    {
    }

    /// <summary>
    /// 车道 A-1（2026-11-20）：<c>LoadWriteableBitmap(String/Stream/ToWidth/ToHeight)</c>
    /// 的内部构造缝——从**已就位的源布局像素**创建可写位图（数组被本实例收编，
    /// 调用方不得再改）。宿主侧布局如实报告为 (format, alphaFormat)。
    /// <para>
    /// Skia 参照（Avalonia.Skia 12.1.1 的 LoadWriteableBitmap* → WriteableBitmapImpl）：
    /// 装载即得可写副本，布局取自解码器输出；本后端的解码器输出 RGBA8888 预乘，
    /// 所以 <see cref="ImpellerBitmapWiring.LoadWriteableBitmap(Stream)"/> 用
    /// (Rgba8888, Premul) 走这里——Lock() 暴露的布局与 Format 属性自洽
    /// （R3 纪律），不与 Skia 的 Bgra 布局强求逐字节同（Avalonia 契约只约束
    /// 自洽性，消费方按 Format 读）。
    /// </para>
    /// </summary>
    internal ImpellerWriteableBitmapImpl(PixelSize size, Vector dpi, PixelFormat format,
        AlphaFormat alphaFormat, byte[] sourcePixels)
        : base(size, dpi)
    {
        if (!PixelConverters.IsSupported(format))
        {
            throw new NotSupportedException($"Avalonia.Impeller 不支持的像素格式：{format}");
        }

        _sourceStride = size.Width * PixelConverters.GetBytesPerPixel(format);
        if (sourcePixels.Length != checked(size.Height * (long)_sourceStride))
        {
            throw new ArgumentException(
                $"初始像素长度必须等于 height * stride（{_sourceStride * size.Height}，收到 {sourcePixels.Length}）",
                nameof(sourcePixels));
        }

        _sourceFormat = format;
        _sourceAlphaFormat = alphaFormat;
        _source = sourcePixels;
        _sourcePin = System.Runtime.InteropServices.GCHandle.Alloc(_source, System.Runtime.InteropServices.GCHandleType.Pinned);
    }

    /// <summary>帧解锁回调之外只读访问的布局描述（Bgra8888 请求 → Bgra8888 报告，诚实）。</summary>
    public PixelFormat? SourceFormat => _sourceFormat;

    public AlphaFormat? SourceAlphaFormat => _sourceAlphaFormat;

    /// <summary>
    /// 可写位图对外报告的布局 = **源布局**（Lock() 暴露的就是它）。
    /// 基座默认报 RGBA8888 只对不可变位图成立；可写位图若沿用它，
    /// <c>WriteableBitmap.Format</c> 会与 <c>Lock().Format</c> 自相矛盾（R3 修正）。
    /// </summary>
    public override PixelFormat? Format => _sourceFormat;

    /// <summary>同上：Lock() 的 AlphaFormat 就是源 alpha 语义。</summary>
    public override AlphaFormat? AlphaFormat => _sourceAlphaFormat;

    public override int Version => _version;

    public override ILockedFramebuffer Lock()
    {
        // Robust（2026-11-21）：Dispose 后的 Lock 基线会对已 Free 的 _sourcePin
        // 调 AddrOfPinnedObject（GCHandle 未定义行为）——点名抛。
        ThrowIfDisposed();
        // Skia 语义：构造 framebuffer 即占锁，帧 Dispose 释放（重入阻塞而非抛异常）。
        System.Threading.Monitor.Enter(Gate);
        return new ImpellerFramebuffer(
            _sourcePin.AddrOfPinnedObject(),
            PixelSize,
            _sourceStride,
            Dpi,
            _sourceFormat,
            _sourceAlphaFormat,
            onDispose: () =>
            {
                try
                {
                    checked { _version++; }
                    MarkDirty();
                }
                finally
                {
                    System.Threading.Monitor.Exit(Gate);
                }
            });
    }

    protected override byte[] BuildRgba8888Premultiplied() =>
        PixelConverters.ToRgba8888Premultiplied(_source, _sourceStride, PixelSize.Width, PixelSize.Height, _sourceFormat, _sourceAlphaFormat);

    protected override void DisposeCore()
    {
        if (_sourcePin.IsAllocated)
        {
            _sourcePin.Free();
        }
    }
}
