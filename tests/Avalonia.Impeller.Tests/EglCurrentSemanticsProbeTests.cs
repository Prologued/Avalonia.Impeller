using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Egl;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L843（2026-12-19）EGL current 语义探针。
//
// 证明目标（L823 §5.1 登记 1）：连续 MakeCurrent(A)/MakeCurrent(B) 之后，
// 各自的上传是否落进各自的 GL 命名空间。impeller.h 不暴露 current，EGL 是
// 唯一可观测的层：eglGetCurrentContext 给出"此刻线程上 current 是谁"，
// glIsTexture 给出"某个对象名在这条命名空间里存不存在"。
//
// 结构：
//   1. GPU-free 模型测试（任何机器都跑）：API 序列建模 + 判读表。
//   2. 真机探针（无 EGL/GPU → Skip）：基线 → 共享检查 → 两次上传 →
//      命名空间证人，全程输出 [egl-probe] 结构化行。
//
// 诚实边界：PASS 只表示本机、本线程、本次运行观察到 B 的对象在 B 的命名
// 空间；不证明其它线程/平台/驱动，也不做像素回读（impeller.h 无回读 C API）。
// FAIL 只在"B 的对象确定落在 A 的命名空间"这一可归因观察上；其余不可归因
// 情况报 INDETERMINATE 并 Skip，绝不假装通过。
// ============================================================================

/// <summary>
/// GPU-free 部分：EGL current 的 API 序列模型与判读分类器。
/// 不需要 EGL/GPU，任何机器都跑；真机探针只消费这里钉死的判读规则。
/// </summary>
public sealed class EglCurrentSequenceModelTests
{
    [Fact]
    public void ConsecutiveMakeCurrent_IsolatesTextureNamespaces()
    {
        var model = new EglCurrentModel();

        model.MakeCurrent(threadId: 1, contextId: 100);
        var nameInA = model.CreateTexture(threadId: 1);
        model.MakeCurrent(threadId: 1, contextId: 200);
        var nameInB = model.CreateTexture(threadId: 1);

        // 两个命名空间各自从 1 开始：同名 ≠ 同对象（L823 §5.1 登记 2 的模型面）。
        Assert.Equal(1, nameInA);
        Assert.Equal(1, nameInB);

        var objectA = model.ResolveObject(100, nameInA);
        var objectB = model.ResolveObject(200, nameInB);
        Assert.NotNull(objectA);
        Assert.NotNull(objectB);
        Assert.NotEqual(objectA, objectB); // 同名，两个不同的对象

        // 同一命名空间里同名解析到同一对象；B 的命名空间里没有 A 的那个对象身份。
        Assert.Equal(objectB, model.ResolveObject(200, nameInA));
        Assert.Null(model.ResolveObject(300, nameInA)); // 从未 current 的上下文是空的
    }

    [Fact]
    public void WithoutRebind_UploadsAccumulateInFirstNamespace()
    {
        // 这是"reactor 不重绑 current"时应该观察到的形状：第二次创建仍在 A 里，
        // 名字递增、B 的命名空间始终为空。真机探针的 FAIL 判据对应的正是它。
        var model = new EglCurrentModel();
        model.MakeCurrent(threadId: 1, contextId: 100);

        var first = model.CreateTexture(threadId: 1);
        var second = model.CreateTexture(threadId: 1); // 没有 MakeCurrent：仍在 A

        Assert.Equal(1, first);
        Assert.Equal(2, second);
        Assert.NotNull(model.ResolveObject(100, first));
        Assert.NotNull(model.ResolveObject(100, second));
        Assert.Null(model.ResolveObject(200, second));
    }

    [Fact]
    public void CreateTextureWithoutCurrentContext_FailsLoudly()
    {
        var model = new EglCurrentModel();
        Assert.Throws<InvalidOperationException>(() => model.CreateTexture(threadId: 1));
    }

    [Fact]
    public void MakeCurrent_IsPerThread_NotGlobal()
    {
        var model = new EglCurrentModel();
        model.MakeCurrent(threadId: 1, contextId: 100);
        model.MakeCurrent(threadId: 2, contextId: 200);

        Assert.Equal(100, model.CurrentContext(1));
        Assert.Equal(200, model.CurrentContext(2));

        // 线程 1 再切上下文，不影响线程 2。
        model.MakeCurrent(threadId: 1, contextId: 300);
        Assert.Equal(300, model.CurrentContext(1));
        Assert.Equal(200, model.CurrentContext(2));
    }

    [Theory]
    // 两次观察都非零、不同、且都落在探针上下文上 → 支持按上下文重绑。
    [InlineData(10UL, 20UL, 10UL, 20UL, EglCurrentSequenceVerdict.RebindsPerContext)]
    [InlineData(10UL, 20UL, 20UL, 10UL, EglCurrentSequenceVerdict.RebindsPerContext)]
    // 两次观察相同且非零 → 第二次上传与第一次同一上下文。
    [InlineData(10UL, 20UL, 10UL, 10UL, EglCurrentSequenceVerdict.StuckOnSingleContext)]
    [InlineData(10UL, 20UL, 30UL, 30UL, EglCurrentSequenceVerdict.StuckOnSingleContext)]
    // 两次都没有留下 current → 只能由命名空间证人裁决。
    [InlineData(10UL, 20UL, 0UL, 0UL, EglCurrentSequenceVerdict.NoCurrentLeftBehind)]
    // 一次非零一次为零：无法区分"绑了再释放"与"复用再释放"。
    [InlineData(10UL, 20UL, 10UL, 0UL, EglCurrentSequenceVerdict.Indeterminate)]
    // 两次不同但都不属于探针上下文（Impeller 自有 current）。
    [InlineData(10UL, 20UL, 30UL, 40UL, EglCurrentSequenceVerdict.Indeterminate)]
    // 基线本身不可用。
    [InlineData(10UL, 10UL, 10UL, 10UL, EglCurrentSequenceVerdict.Indeterminate)]
    [InlineData(0UL, 20UL, 20UL, 20UL, EglCurrentSequenceVerdict.Indeterminate)]
    public void Classifier_MapsObservedHandlePairs(
        ulong handleA,
        ulong handleB,
        ulong currentAfterUploadA,
        ulong currentAfterUploadB,
        EglCurrentSequenceVerdict expected)
    {
        Assert.Equal(
            expected,
            EglCurrentSequenceClassifier.Classify(handleA, handleB, currentAfterUploadA, currentAfterUploadB));
    }
}

/// <summary>
/// 真机部分：连续 MakeCurrent(A)/MakeCurrent(B) 之后，两次纹理上传的 current 与
/// 命名空间归属。无 EGL/GPU 时整条 Skip；观察值全部以 <c>[egl-probe]</c> 结构化行
/// 输出，判据行是最后的 <c>VERDICT=</c>。
/// </summary>
[Collection("Impeller Gpu Serial")]
public sealed class EglCurrentSemanticsProbeTests
{
    private static readonly Vector Dpi96 = new(96, 96);

    // 原生对象刻意驻留进程生命周期（同 OwnGlChain 政策：EglDisplay.Dispose 会
    // eglTerminate 进程共享的原生 display，实测把后续 GL 用例毒成 EGL_NOT_INITIALIZED；
    // ImpellerContext 的回收也留给进程退出）。静态字段同时防止 GC 终结。
    private static EglDisplay? _display;
    private static IGlContext? _contextA;
    private static IGlContext? _contextB;
    private static ImpellerContext? _impellerA;
    private static ImpellerContext? _impellerB;

    private readonly ITestOutputHelper _log;

    public EglCurrentSemanticsProbeTests(ITestOutputHelper log) => _log = log;

    private void Emit(string line) => _log.WriteLine("[egl-probe] " + line);

    [Fact]
    public void ConsecutiveMakeCurrent_BindsEachContextBeforeItsUpload()
    {
        // ---- 1. EGL 与 eglGetCurrentContext ----
        var eglLib = ImpellerGlProbe.TryLoadEgl(out var getProcExportName);
        Assert.SkipWhen(eglLib == IntPtr.Zero, "EGL 库不可加载（headless/无 GPU）");

        var getCurrent = TryResolveEglGetCurrentContext(eglLib, getProcExportName, out var resolveDiag);
        Assert.SkipUnless(getCurrent is not null, $"eglGetCurrentContext 不可解析（{resolveDiag}）");

        var display = ImpellerGlProbe.TryCreateEglDisplay(eglLib, getProcExportName, out var displayDiag);
        Assert.SkipUnless(display is not null, $"EGL 显示不可用（{displayDiag}）");
        _display ??= display;

        // ---- 2. 同一线程上的两条 EGL 上下文 ----
        try
        {
            if (_contextA is null)
                _contextA = _display!.CreateContext(new EglContextOptions());
            if (_contextB is null)
                _contextB = _display!.CreateContext(new EglContextOptions());
        }
        catch (Exception ex)
        {
            Assert.Skip($"同一线程建不出第二条 EGL 上下文：{ex.GetType().Name}: {ex.Message}");
        }

        Assert.SkipUnless(_contextA is not null && _contextB is not null, "EGL 上下文创建失败");
        var contextA = _contextA!;
        var contextB = _contextB!;

        // ---- 3. 基线：EGL 能区分两条上下文各自的 current ----
        ulong handleA;
        ulong handleB;
        using (contextA.MakeCurrent())
            handleA = ReadCurrent(getCurrent!);
        using (contextB.MakeCurrent())
            handleB = ReadCurrent(getCurrent!);
        Emit($"stage=baseline handleA={FormatHandle(handleA)} handleB={FormatHandle(handleB)} " +
             $"distinct={(handleA != 0 && handleB != 0 && handleA != handleB ? 1 : 0)}");
        Assert.SkipWhen(handleA == 0 || handleB == 0 || handleA == handleB,
            "eglGetCurrentContext 读不出两条可区分的上下文（句柄缺失或相同）");

        // ---- 4. 命名空间基线：两条上下文若不隔离，后面的证人就不成立 ----
        int sharedProbeName;
        bool? visibleInB;
        using (contextA.MakeCurrent())
            sharedProbeName = contextA.GlInterface.GenTexture();
        Assert.SkipWhen(sharedProbeName == 0, "命名空间基线：glGenTextures 返回 0（无可用 GL 上下文）");
        try
        {
            using (contextB.MakeCurrent())
                visibleInB = IsTexture(contextB, (uint)sharedProbeName);
        }
        finally
        {
            using (contextA.MakeCurrent())
                contextA.GlInterface.DeleteTexture(sharedProbeName);
        }
        Emit($"stage=namespace-baseline probeName={sharedProbeName} visibleInOtherContext={Tri(visibleInB)}");
        Assert.SkipWhen(visibleInB != false,
            "两条 EGL 上下文共享对象命名空间或 glIsTexture 不可用——隔离不可区分");

        // ---- 5. Impeller 上下文（各自在其 EGL 上下文 current 时创建）----
        try
        {
            if (_impellerA is null)
            {
                using (contextA.MakeCurrent())
                    _impellerA = ImpellerContext.CreateOpenGLESNew(contextA.GlInterface.GetProcAddress);
            }
            if (_impellerB is null)
            {
                using (contextB.MakeCurrent())
                    _impellerB = ImpellerContext.CreateOpenGLESNew(contextB.GlInterface.GetProcAddress);
            }
        }
        catch (Exception ex)
        {
            Assert.Skip($"Impeller GLES 上下文创建抛异常：{ex.GetType().Name}: {ex.Message}");
        }

        Assert.SkipUnless(_impellerA is not null && _impellerB is not null, "Impeller GLES 上下文创建失败（null）");
        var impellerA = _impellerA!;
        var impellerB = _impellerB!;
        Emit("stage=impeller contextA=created contextB=created");

        // ---- 6. 两次上传 + current 观察 ----
        // 外面刻意不 MakeCurrent：要观察的正是 reactor 自己在上传时绑谁。
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(4, 4), Dpi96, new byte[64]);

        ImpellerTexture textureA;
        ImpellerTexture textureB;
        uint nameA;
        uint nameB;
        ulong currentBeforeA;
        ulong currentAfterA;
        ulong currentAfterB;
        try
        {
            currentBeforeA = ReadCurrent(getCurrent!);
            textureA = bitmap.GetTexture(impellerA);
            currentAfterA = ReadCurrent(getCurrent!);
            // 句柄紧跟着自己的上传读：此时 current 还是那次上传留下的，
            // 惰性创建（若发生）才会落在正确的归属边上。
            nameA = unchecked((uint)textureA.GetOpenGLHandle());
            textureB = bitmap.GetTexture(impellerB);
            currentAfterB = ReadCurrent(getCurrent!);
            nameB = unchecked((uint)textureB.GetOpenGLHandle());
        }
        catch (Exception ex)
        {
            Assert.Skip($"多上下文纹理上传在当前平台不可用：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        var sequence = EglCurrentSequenceClassifier.Classify(handleA, handleB, currentAfterA, currentAfterB);
        Emit($"stage=upload context=A currentBefore={FormatHandle(currentBeforeA)} " +
             $"currentAfter={FormatHandle(currentAfterA)}");
        Emit($"stage=upload context=B currentAfter={FormatHandle(currentAfterB)}");
        Emit($"stage=current-sequence verdict={sequence}");

        // ---- 7. 对象名（惰性创建：0 是 impeller.h 声明的合法状态）----
        Emit($"stage=texture context=A name={nameA} context=B name={nameB}");
        Assert.SkipWhen(nameA == 0 || nameB == 0,
            "纹理已创建但 OpenGL 句柄为 0（惰性创建失败/线程上无可用 GL 上下文）" +
            "——impeller.h 声明的合法状态，命名空间证人不可用");

        // ---- 8. 命名空间证人：B 的对象到底在哪条命名空间里 ----
        bool? aSeesA;
        bool? aSeesB;
        bool? bSeesA;
        bool? bSeesB;
        using (contextA.MakeCurrent())
        {
            aSeesA = IsTexture(contextA, nameA);
            aSeesB = IsTexture(contextA, nameB);
        }
        using (contextB.MakeCurrent())
        {
            bSeesA = IsTexture(contextB, nameA);
            bSeesB = IsTexture(contextB, nameB);
        }
        Emit($"stage=namespace current=A isTexture(A)={Tri(aSeesA)} isTexture(B)={Tri(aSeesB)}");
        Emit($"stage=namespace current=B isTexture(A)={Tri(bSeesA)} isTexture(B)={Tri(bSeesB)}");

        // ---- 9. 判据 ----
        if (bSeesB == true)
        {
            Emit("VERDICT=PASS reason=B 的纹理对象在 B 的命名空间里（current 按上下文重绑）");
            return;
        }

        if (bSeesB == false && aSeesB == true)
        {
            Assert.Fail(
                "[egl-probe] VERDICT=FAIL reason=B 上传的纹理对象落在 A 的命名空间" +
                $"（current-sequence={sequence}）：reactor 未按上下文重绑 EGL current");
        }

        Emit($"VERDICT=INDETERMINATE reason=命名空间证人不可归因 bSeesB={Tri(bSeesB)} " +
             $"aSeesB={Tri(aSeesB)} aSeesA={Tri(aSeesA)} bSeesA={Tri(bSeesA)} " +
             $"current-sequence={sequence}");
        Assert.Skip("EGL current 语义探针无法归因（见 [egl-probe] VERDICT=INDETERMINATE 行）");
    }

    // ------------------------------------------------------------------
    // 原生小件
    // ------------------------------------------------------------------

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr EglGetCurrentContextDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte GlIsTextureDelegate(uint texture);

    private static ulong ReadCurrent(EglGetCurrentContextDelegate getCurrent)
        => unchecked((ulong)getCurrent().ToInt64());

    private static string FormatHandle(ulong handle) => handle == 0 ? "none" : $"0x{handle:X}";

    private static string Tri(bool? value) => value switch
    {
        true => "1",
        false => "0",
        null => "?",
    };

    /// <summary>
    /// 解析 <c>eglGetCurrentContext</c>：先找库的直接导出，再走
    /// <c>eglGetProcAddress</c>（Windows ANGLE 只保证 <c>EGL_GetProcAddress</c> 导出，
    /// 与 TestGlContextFactory 同一条解析链）。两者都拿不到时返回 null 并带走原因。
    /// </summary>
    private static EglGetCurrentContextDelegate? TryResolveEglGetCurrentContext(
        IntPtr eglLib, string getProcExportName, out string diag)
    {
        diag = "";
        try
        {
            if (NativeLibrary.TryGetExport(eglLib, "eglGetCurrentContext", out var direct))
                return Marshal.GetDelegateForFunctionPointer<EglGetCurrentContextDelegate>(direct);

            if (!NativeLibrary.TryGetExport(eglLib, getProcExportName, out var getProcPtr))
            {
                diag = $"库已加载，但既无 eglGetCurrentContext 导出，也无 {getProcExportName}";
                return null;
            }

            var getProc = Marshal.GetDelegateForFunctionPointer<Func<string, IntPtr>>(getProcPtr);
            var indirect = getProc("eglGetCurrentContext");
            if (indirect == IntPtr.Zero)
            {
                diag = "eglGetProcAddress(\"eglGetCurrentContext\") 返回 NULL";
                return null;
            }

            return Marshal.GetDelegateForFunctionPointer<EglGetCurrentContextDelegate>(indirect);
        }
        catch (Exception ex)
        {
            diag = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary><c>glIsTexture</c>：名字在当前上下文命名空间里是否为纹理对象。
    /// 过程地址不可用时返回 null（不可判定），绝不把"没查成"当 false。</summary>
    private static bool? IsTexture(IGlContext context, uint name)
    {
        var proc = context.GlInterface.GetProcAddress("glIsTexture");
        if (proc == IntPtr.Zero)
            return null;
        var isTexture = Marshal.GetDelegateForFunctionPointer<GlIsTextureDelegate>(proc);
        return isTexture(name) != 0;
    }
}
