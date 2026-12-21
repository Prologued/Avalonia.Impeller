using System;
using System.Runtime.InteropServices;
using System.Threading;
using NImpeller;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// 测试专用的 GLES 上下文工厂（租约式）。
///
/// <para><b>为什么不能传 null 委托（2026-11-19 WSL2 实证）</b>：测试曾以
/// <c>CreateOpenGLESNew((Func&lt;string,IntPtr&gt;?)null)</c> 表达"平台默认解析"，
/// Windows 上 context 创建先失败、测试走 Skip 分支从未到达回调，所以没暴露；
/// Linux（有 DISPLAY）上 EGL 初始化成功进入 proc 回调阶段，NImpeller 的包装
/// lambda 解引用 null 委托 → NRE 穿越 P/Invoke 边界 → xUnit FATAL、
/// testhost 挂死（rc=124，无栈：<c>ImpellerContext.&lt;&gt;c__DisplayClass4_0.
/// &lt;CreateOpenGLESNew&gt;b__0</c>）。此 helper 用生产实现同款的解析链
/// （eglGetProcAddress → 解析不到返回 IntPtr.Zero，由 Impeller 判定创建失败），
/// context 创建失败时返回 null——测试的 Skip 分支语义不变。</para>
///
/// <para><b>为什么是租约（L756，2026-12-18）</b>：旧实现是无锁的进程级共享缓存，
/// 调用方写的是 <c>using var _ = context;</c>——第一个测试跑完就把共享实例
/// <c>Dispose</c> 掉，之后任何测试（或并行集合里的测试）拿到的都是已释放上下文；
/// 无锁又让两个测试可能同时"拿到并释放"同一个实例。
/// 现在每次使用取一条 <see cref="TestGlContextLease"/>：池内引用计数 +1，
/// 租约 <c>Dispose</c> 只 -1 并归还池，<b>原生上下文归池所有、进程生命周期内不释放</b>。
/// 任一测试的 Dispose 都不会伤到别人。要真正拥有并释放上下文的测试请自建
/// （如 <c>L13/L13ParityTargets.cs</c>、<c>ImpellerDrawingAndInterfaceTests</c> 的探测）；
/// GLES 上下文按 impeller.h 只应在其创建线程上创建/使用/回收，池化共享实例
/// 沿用改造前"进程内唯一上下文"的既有形态，跨线程亲和性是既有残余风险。</para>
/// </summary>
internal static class TestGlContextFactory
{
    private static readonly object Gate = new();

    /// <summary>池里唯一的共享上下文（惰性创建；进程内只建一次）。</summary>
    private static ImpellerContext? _pooled;

    /// <summary>已租出但未归还的租约数（引用计数，诊断/测试可见）。</summary>
    private static int _outstanding;

    private static bool _attempted;

    /// <summary>
    /// 取一条租约。平台上下文创建失败时返回 null（调用方照旧走 Skip 分支）。
    /// 线程安全：创建与计数都在 <see cref="Gate"/> 内。
    /// </summary>
    public static TestGlContextLease? TryAcquire()
    {
        if (TestPlatformGpuGate.Disabled)
            return null;
        lock (Gate)
        {
            if (!_attempted)
            {
                _attempted = true;
                _pooled = CreatePlatformContext();
            }

            if (_pooled is null)
                return null;

            _outstanding++;
            return new TestGlContextLease(_pooled);
        }
    }

    /// <summary>
    /// 租约归还：只递减引用计数，绝不释放原生上下文（理由见类型注释）。
    /// 只认本池租出的实例；重复归还不记账（租约自身另有幂等标志）。
    /// </summary>
    internal static void ReturnToPool(ImpellerContext context)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(context, _pooled))
                return;
            if (_outstanding > 0)
                _outstanding--;
        }
    }

    /// <summary>池状态诊断：未归还租约数 + 池上下文是否已创建（测试断言用）。</summary>
    internal static (int Outstanding, bool Pooled) PoolStateForTests
    {
        get { lock (Gate) { return (_outstanding, _pooled is not null); } }
    }

    private static ImpellerContext? CreatePlatformContext()
    {
        try
        {
            string[] candidates = OperatingSystem.IsWindows()
                ? new[] { "av_libglesv2.dll", "libEGL.dll", "opengl32.dll" }
                : new[] { "libEGL.so.1", "libEGL.so" };
            foreach (var name in candidates)
            {
                if (!NativeLibrary.TryLoad(name, out var lib))
                    continue;
                if (!NativeLibrary.TryGetExport(lib, "eglGetProcAddress", out var export))
                    continue;
                var eglGet = Marshal.GetDelegateForFunctionPointer<Func<string, IntPtr>>(export);
                var context = ImpellerContext.CreateOpenGLESNew(name => eglGet(name));
                if (context is not null)
                    return context;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 一条 GL 上下文租约。持有 <see cref="Context"/> 期间池不会释放它；
/// <see cref="Dispose"/> 幂等，只把引用还给池，<b>从不</b>释放原生上下文。
/// 不要对 <see cref="Context"/> 本身调用 Dispose——那会绕过引用计数。
/// </summary>
internal sealed class TestGlContextLease : IDisposable
{
    private int _returned;

    internal TestGlContextLease(ImpellerContext context) => Context = context;

    /// <summary>租约期间可用的共享上下文（只读；不要释放它）。</summary>
    public ImpellerContext Context { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _returned, 1) == 0)
            TestGlContextFactory.ReturnToPool(Context);
    }
}
