using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// P1-6（2026-11-18）：ImageBrush 此前整类静默不画——PaintMapper.TryCreateColorSource
// 的 default 分支返回 null，TryCreateFill 于是丢弃 paint、什么都不绘制，只在
// 探针日志留一句 "unmapped-brush"。零件 ImpellerDrawingContextImpl.CreateImageColorSource
// 早就存在（Colors source 创建 + 平铺模式映射），只是没人调用。
//
// 判据（CPU 侧主判据，无需 GPU）：
//   ① 无 context / 源为 null / 跨后端位图 → 诚实跳过（null paint），不抛；
//   ② 纯色/渐变画刷的既有路径不受影响（回归位）；
//   ③ 能力门控：有真实 GL context 时 ImageBrush 填充真的写进 DisplayList
//      （不再落进 unmapped 分支），无 EGL 宿主如实 Skip。
//
// 纹理内容真值（像素）不在这里——纹理上传由 R3 的能力门控用例覆盖。
// ============================================================================

// L806：本类末尾的 ImageBrush_WithRealContext 取用进程级共享 GLES 上下文
// （TestGlContextFactory），必须与其它 GL 消费者落在同一互斥域。
[Collection("Impeller Gpu Serial")]
public class P1ImageBrushTests
{
    /// <summary>
    /// 造一张**本后端的公开 Bitmap**（ImageBrush 只收 IImageBrushSource，那是
    /// Avalonia.Media.Imaging.Bitmap 的公共身份）。
    /// <para>
    /// 走反射调 internal 构造器 <c>Bitmap(IBitmapImpl)</c>，**不碰
    /// AvaloniaLocator**：早先版本把 IPlatformRenderInterface 临时绑进全局再
    /// 用 ToFunc 还原，若之前没有注册就留下一个返回 null 的注册——之后任何
    /// 请求都会抛 "Unable to locate 'Avalonia.Platform.IPlatformRenderInterface'"
    /// 并让别的测试类整片红（实测 5 次全量跑里 1 次 13 条 text 用例级联）。
    /// 全局状态在测试里只读不写。
    /// </para>
    /// </summary>
    private static Bitmap CreatePublicBitmap(ImpellerRenderInterface api, byte[] png)
    {
        using var stream = new MemoryStream(png);
        var impl = api.LoadBitmap(stream); // 真实装载路径（钩子 → PNG 解码）
        var ctor = typeof(Bitmap).GetConstructor(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(Avalonia.Platform.IBitmapImpl) },
            modifiers: null);
        if (ctor is null)
        {
            // 反射失配时退回公共路径（会走 locator；这里显式说明而不是静默换路）。
            throw new InvalidOperationException(
                "Bitmap(IBitmapImpl) 构造器未找到——Avalonia 版本漂移，需更新测试接缝");
        }

        return (Bitmap)ctor.Invoke(new[] { impl });
    }

    private static ImpellerRenderInterface CreateApi(out Bitmap bitmap, byte[] png)
    {
        var api = new ImpellerRenderInterface(probeForContext: false)
        {
            BitmapHooks = ImpellerBitmapWiring.CreateDefaultHooks(),
        };
        bitmap = CreatePublicBitmap(api, png);
        return api;
    }

    private static readonly byte[] OnePixelPng = BuildOnePixelPng();

    private static byte[] BuildOnePixelPng()
        => Convert.FromBase64String(
            // 1x1 不透明红 PNG（Python zlib 手工生成并核对，与本仓库编码器无关）。
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");

    [Fact]
    public void ImageBrush_WithoutContext_IsSkippedHonestly_NotThrown()
    {
        // 无 GPU context：位图刷诚实跳过（null paint）而不是崩渲染循环。
        using var api = CreateApi(out var bitmap, OnePixelPng);
        try
        {
            var brush = new ImageBrush(bitmap);
            Assert.Null(PaintMapper.TryCreateFill(brush, 1.0, new Rect(0, 0, 16, 16)));
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }

    [Fact]
    public void ImageBrush_WithNullSource_DrawsNothing_NoThrow()
    {
        // Skia 语义：无源位图的 ImageBrush 画透明 → 跳过绘制是等价结果。
        var brush = new ImageBrush();
        Assert.Null(PaintMapper.TryCreateFill(brush, 1.0, new Rect(0, 0, 16, 16)));
        Assert.Null(PaintMapper.TryCreateStroke(
            new Pen(brush), 1.0, new Rect(0, 0, 16, 16)));
    }

    [Fact]
    public void SolidAndGradientBrushes_AreUnaffectedByTheImageBrushBranch()
    {
        // 回归：位图刷分支插在 ApplyCommon 里，纯色/渐变必须一字不差照旧。
        using var solid = PaintMapper.TryCreateFill(Brushes.Red, 1.0, new Rect(0, 0, 8, 8));
        Assert.NotNull(solid);

        using var gradient = PaintMapper.TryCreateFill(
            new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Colors.Red, 0),
                    new GradientStop(Colors.Blue, 1),
                },
            }, 1.0, new Rect(0, 0, 8, 8));
        Assert.NotNull(gradient);
    }

    [Fact]
    public void ImageBrush_BitmapIsResolvableThroughTheInternalIImageBrushSource()
    {
        // P1-6 的第二个地基：IImageBrushSource.Bitmap 是 **internal** 成员
        // （只有 Avalonia.Skia 这类友元能直读），所以 PaintMapper 走反射取值。
        // 反射路径必须真的解析出本后端位图——否则 TryApplyImageBrush 会在
        // "unresolvable" 分支静默跳过，功能等于没接。
        using var api = CreateApi(out var bitmap, OnePixelPng);
        try
        {
            IImageBrushSource source = bitmap;
            var resolved = PaintMapper.ResolveImageBrushBitmapForTests(source);
            Assert.NotNull(resolved);
            Assert.IsAssignableFrom<ImpellerBitmapBase>(resolved);
            Assert.Equal(new PixelSize(1, 1), resolved!.PixelSize);
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }

    [Fact]
    public void ImageBrush_WithRealContext_PaintsInsteadOfBeingSkipped()
    {
        // 能力门控端到端：ImageBrush 作为填充真的进了 DisplayList。这里用
        // "有 context 时非 null paint"作为判据——paint 为 null 就说明它又落回
        // 了 unmapped 分支（P1-6 之前的整类静默不画）。
        TestGlContextLease? contextLease = null;
        try
        {
            contextLease = TestGlContextFactory.TryAcquire();
        }
        catch (Exception)
        {
            contextLease = null;
        }

        Assert.SkipUnless(contextLease is not null,
            "本机无可用 Impeller OpenGLES 上下文——ImageBrush 纹理上传路径不可验证");

        using var _ = contextLease;
        var context = contextLease!.Context;
        using var api = CreateApi(out var bitmap, OnePixelPng);
        try
        {
            var brush = new ImageBrush(bitmap);
            using var paint = PaintMapper.TryCreateFill(brush, 1.0, new Rect(0, 0, 16, 16), context);
            Assert.NotNull(paint);

            // 再走一遍真实绘制上下文（DL 记录）：不抛且产出非空 DL。
            var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(16, 16), new Vector(96, 96), context);
            using (var ctx = rt.CreateDrawingContext())
                ctx.DrawRectangle(brush, null, new Rect(0, 0, 16, 16));
            Assert.NotNull(rt.LastDisplayList);
            rt.LastDisplayList!.Dispose();
            rt.Dispose();
        }
        finally
        {
            bitmap.Dispose();
            api.Dispose();
        }
    }
}
