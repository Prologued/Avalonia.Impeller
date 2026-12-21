using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Egl;
using Avalonia.Platform;
using NImpeller;

namespace Avalonia.Impeller.Tests.L13;

/// <summary>测试自有的离屏 GL 链（位图场景用）：EGL 显示/上下文 + Impeller GLES
/// context + 自建 FBO + 同步 glReadPixels。与产品的 EnsureState/EnsureFramebuffer
/// 逐步对齐（ImpellerGlProbe 的 EGL 加载件直接复用）。</summary>
internal sealed class OwnGlChain : IDisposable
{
    private readonly object _gate = new();
    private EglDisplay? _display;
    private IGlContext? _gl;
    private ImpellerContext? _impeller;
    private int _fbo = -1;
    private int _texture = -1;
    private int _fboW, _fboH;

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

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadPixelsDel(int x, int y, int width, int height, int format, int type, IntPtr data);

    private ReadPixelsDel? _readPixels;

    public bool IsAvailable(out string reason)
    {
        if (global::Avalonia.Impeller.Tests.TestPlatformGpuGate.Disabled)
        {
            reason = "Linux headless CI: native GLES chain disabled";
            return false;
        }
        lock (_gate) return Ensure(out reason);
    }

    /// <summary>位图场景要的：接线进 RTB 的 Impeller context（线程：谁调谁建，
    /// GLES 线程亲和由 _gate 串行 + MakeCurrent 兜住）。</summary>
    public ImpellerContext? Context
    {
        get { lock (_gate) return Ensure(out _) ? _impeller : null; }
    }

    private bool Ensure(out string reason)
    {
        reason = "";
        if (_impeller is not null)
            return true;

        var eglLib = ImpellerGlProbe.TryLoadEgl(out var getProcExportName);
        if (eglLib == IntPtr.Zero)
        {
            reason = "EGL 库不可加载";
            return false;
        }
        var display = ImpellerGlProbe.TryCreateEglDisplay(eglLib, getProcExportName, out var diag);
        if (display is null)
        {
            reason = $"EGL 显示不可用（{diag}）";
            return false;
        }
        try
        {
            var gl = display.CreateContext(new EglContextOptions());
            if (gl is not IGlContext glContext)
            {
                display.Dispose();
                reason = "EGL 上下文不可用";
                return false;
            }
            ImpellerContext? imp;
            try
            {
                using (glContext.MakeCurrent())
                    imp = ImpellerContext.CreateOpenGLESNew(glContext.GlInterface.GetProcAddress);
            }
            catch (Exception ex)
            {
                glContext.Dispose();
                display.Dispose();
                reason = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
            if (imp is null)
            {
                glContext.Dispose();
                display.Dispose();
                reason = "Impeller GLES 上下文创建失败";
                return false;
            }
            _display = display;
            _gl = glContext;
            _impeller = imp;
            return true;
        }
        catch (Exception ex)
        {
            display.Dispose();
            reason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>录制期 MakeCurrent 作用域：ImpellerDrawingContextImpl 的位图
    /// 绘制在**录制时**就做纹理上传（GetTexture→TextureCreateWithContentsNew），
    /// GL 调用要求上下文 current——窗口路径天然如此（渲染线程全程 current），
    /// 测试链必须在 scene.Draw 外面自己兜住。</summary>
    public IDisposable MakeCurrentScope()
    {
        lock (_gate)
        {
            if (!Ensure(out var reason))
                throw new InvalidOperationException($"自有链不可用：{reason}");
            return _gl!.MakeCurrent();
        }
    }

    /// <summary>把 DL 画进自建 FBO 并同步回读（顶行优先 RGBA8888 预乘）。</summary>
    public bool TryRender(ImpellerDisplayList dl, PixelSize size, byte[] dest, out string reason)
    {
        lock (_gate)
        {
            if (!Ensure(out reason)) return false;
            var gl = _gl!;
            try
            {
                using (gl.MakeCurrent())
                {
                    EnsureFramebuffer(gl, size.Width, size.Height);
                    if (_fbo < 0)
                    {
                        reason = "测试 FBO 创建失败";
                        return false;
                    }
                    var surface = _impeller!.SurfaceCreateWrappedFBONew(
                        (ulong)_fbo, ImpellerPixelFormat.kImpellerPixelFormatRGBA8888,
                        new ImpellerISize(size.Width, size.Height));
                    if (surface is null)
                    {
                        reason = "FBO wrap failed";
                        return false;
                    }
                    try
                    {
                        if (surface.DrawDisplayList(dl) == 0)
                        {
                            reason = "DrawDisplayList failed";
                            return false;
                        }
                        surface.Present();
                    }
                    finally
                    {
                        surface.Dispose();
                    }

                    gl.GlInterface.BindFramebuffer(GlFramebuffer, _fbo);
                    _readPixels ??= Marshal.GetDelegateForFunctionPointer<ReadPixelsDel>(
                        gl.GlInterface.GetProcAddress("glReadPixels"));
                    var rowBytes = size.Width * 4;
                    var needed = checked((long)size.Height * rowBytes);
                    var staging = new byte[needed];
                    var handle = GCHandle.Alloc(staging, GCHandleType.Pinned);
                    try
                    {
                        _readPixels(0, 0, size.Width, size.Height, GlRgba, GlUnsignedByte,
                            handle.AddrOfPinnedObject());
                    }
                    finally
                    {
                        handle.Free();
                    }
                    ImpellerReadbackRows.FlipBottomUpToTopDown(
                        staging, rowBytes, dest, rowBytes, size.Width, size.Height);
                    reason = "";
                    return true;
                }
            }
            catch (Exception ex)
            {
                reason = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }
    }

    private void EnsureFramebuffer(IGlContext gl, int width, int height)
    {
        if (_fbo >= 0 && _fboW == width && _fboH == height) return;
        var g = gl.GlInterface;
        if (_fbo >= 0)
        {
            try { g.BindFramebuffer(GlFramebuffer, 0); } catch { }
            g.DeleteFramebuffer(_fbo);
            g.DeleteTexture(_texture);
            _fbo = -1;
            _texture = -1;
        }
        var texture = g.GenTexture();
        g.BindTexture(GlTexture2D, texture);
        g.TexImage2D(GlTexture2D, 0, GlRgba8, width, height, 0, GlRgba, GlUnsignedByte, IntPtr.Zero);
        g.TexParameteri(GlTexture2D, GlTextureMinFilter, GlNearest);
        g.TexParameteri(GlTexture2D, GlTextureMagFilter, GlNearest);
        g.TexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
        g.TexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
        var fbo = g.GenFramebuffer();
        g.BindFramebuffer(GlFramebuffer, fbo);
        g.FramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GlTexture2D, texture, 0);
        if (g.CheckFramebufferStatus(GlFramebuffer) != GlFramebufferComplete)
        {
            try { g.BindFramebuffer(GlFramebuffer, 0); } catch { }
            g.DeleteFramebuffer(fbo);
            g.DeleteTexture(texture);
            _fbo = -1;
            return;
        }
        _texture = texture;
        _fbo = fbo;
        _fboW = width;
        _fboH = height;
    }

    public void Dispose()
    {
        // 策略性泄漏（与产品 ImpellerOffscreenRenderer 同政策）：EglDisplay 的
        // Dispose 会 eglTerminate **进程共享的原生 display**——实测把后面的
        // 产品离屏用例全部毒成 EGL_NOT_INITIALIZED（2026-11-23 本机复现）。
        // 测试链是进程级单例（Shared），跨线程回收 GLES 上下文本来也是 UB。
        lock (_gate)
        {
            _impeller?.Dispose();
            _impeller = null;
            _gl = null;
            _display = null;
        }
    }

    /// <summary>进程级单例：GLES 上下文跨线程回收是 UB，EGL display 更不能
    /// 每场景一建一拆（见 Dispose 注释）——整个测试进程共用一条链。</summary>
    public static OwnGlChain Shared { get; } = new();
}

