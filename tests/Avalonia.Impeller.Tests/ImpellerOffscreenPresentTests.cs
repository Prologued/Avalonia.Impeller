using System.Text.RegularExpressions;
using Avalonia.Impeller.Platform;
using Xunit;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L404（2026-12-17 车道 L404-impeller-10）——离屏路径的返回码不失明。
//
// 来源：L385 REPORT「残留缺口 3」——`ImpellerOffscreenRenderer.cs:935` 裸调
// `surface.Present();` 丢弃返回码，是全仓第三处 Present 调用，唯独它不读
// 「0 = 失败、非零 = 成功」的本仓约定（另外两处：ImpellerRenderBackendSelector
// 与 ImpellerVulkanProbe 的 `Present() != 0`）。
//
// 本文件钉三件事：
//   ① 约定本身是纯函数（IsPresentSuccess / IsUnmapSuccess），带对偶；
//   ② 离屏源码真的读 Present 返回码、失败时给 reason + 诊断、且不再泄漏 surface；
//   ③ 同一批扫描覆盖其余被丢弃的返回值（glUnmapBuffer 的 GLboolean、
//      glReadPixels 的 GetProcAddress 空指针），防止下次又静默失明。
//
// 车道纪律：本文件**只写不跑**（禁跑测试）；判据由主会话实跑。GL 那一半只能
// 真机证，这里守的是装配形状与纯判定。
// ============================================================================

public sealed class ImpellerOffscreenPresentTests
{
    // ---- ① 纯判定：对偶 ------------------------------------------------

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(-1, true)]
    [InlineData(int.MaxValue, true)]
    [InlineData(int.MinValue, true)]
    public void PresentReturn_OnlyZeroIsFailure(int presentResult, bool expectedSuccess)
    {
        // 对偶：0 必假、任何非零必真（与 `Present() != 0` 逐字同义）。
        Assert.Equal(expectedSuccess, ImpellerOffscreenRenderer.IsPresentSuccess(presentResult));
        Assert.Equal(presentResult != 0, ImpellerOffscreenRenderer.IsPresentSuccess(presentResult));
    }

    [Fact]
    public void UnmapReturn_OnlyGlFalseIsFailure()
    {
        // GLboolean：0 = GL_FALSE（内容失效）、非零 = GL_TRUE。
        Assert.False(ImpellerOffscreenRenderer.IsUnmapSuccess(0));
        Assert.True(ImpellerOffscreenRenderer.IsUnmapSuccess(1));
        Assert.True(ImpellerOffscreenRenderer.IsUnmapSuccess(2));
        Assert.True(ImpellerOffscreenRenderer.IsUnmapSuccess(255));
    }

    [Fact]
    public void PresentConvention_IsNotRedefinedLocally()
    {
        // 另外两处调用点仍以 `Present() != 0` 读同一约定；这里改了而那里没改，
        // 或者反过来，都会在这里先撞上。
        Assert.Contains("surface.Present() != 0",
            LoadImpellerSource("ImpellerRenderBackendSelector.cs"));
        Assert.Contains("surface.Present() != 0",
            LoadImpellerSource(Path.Combine("Platform", "ImpellerVulkanProbe.cs")));
    }

    // ---- ② 离屏 Present：读返回码 + 记账 + 不泄漏 ------------------------

    [Fact]
    public void OffscreenRender_ReadsThePresentReturnCode_AndFailsOnZero()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerOffscreenRenderer.cs"));
        var method = ExtractMethod(all, "private static ImpellerSurface? RenderIntoFramebuffer(");

        // ① 不再裸调：整段没有"丢弃返回码"的独立语句。
        Assert.False(Regex.IsMatch(method, @"(?m)^\s*surface\.Present\(\);\s*$"),
            "不得再有裸调 surface.Present();（返回码必须被接收）");
        Assert.Contains("var presented = surface.Present();", method);

        // ② 0 = 失败：显式门 + reason + 诊断 + 如实返回 null。
        var gateAt = method.IndexOf("if (!IsPresentSuccess(presented))", StringComparison.Ordinal);
        Assert.True(gateAt >= 0, "Present 的返回码必须经 IsPresentSuccess 显式判定");
        var failureBlock = ExtractBlock(method, gateAt);
        Assert.Contains("reason =", failureBlock);
        Assert.Contains("ImpellerBackendDiagnostics.Note(\"offscreen-present\"", failureBlock);
        Assert.Contains("return null;", failureBlock);

        // ③ 成功路径不变：判定之后才清 reason、交出租约。
        var clearAt = method.IndexOf("reason = \"\";", gateAt, StringComparison.Ordinal);
        var handOffAt = method.IndexOf("handedOff = true;", gateAt, StringComparison.Ordinal);
        var successReturnAt = method.IndexOf("return surface;", gateAt, StringComparison.Ordinal);
        Assert.True(clearAt > gateAt && handOffAt > clearAt && successReturnAt > handOffAt,
            "成功路径必须是：判定通过 → reason 清空 → 标记已交出 → 返回 surface");
    }

    [Fact]
    public void OffscreenRender_DisposesTheSurfaceOnEveryFailureExit()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerOffscreenRenderer.cs"));
        var method = ExtractMethod(all, "private static ImpellerSurface? RenderIntoFramebuffer(");

        // 旧代码在失败 return 上把 surface 漏给 GC（ImpellerSurface 无可依赖终结器）。
        Assert.Contains("var handedOff = false;", method);
        var finallyAt = method.IndexOf("finally", StringComparison.Ordinal);
        Assert.True(finallyAt > 0, "释放必须走 finally（异常与失败 return 同一出口）");
        var disposeGuard = ExtractBlock(method, method.IndexOf("if (!handedOff)", finallyAt, StringComparison.Ordinal));
        Assert.Contains("surface.Dispose()", disposeGuard);
    }

    // ---- ③ glGetError：静默 swap 失败至少可诊断 --------------------------

    [Fact]
    public void OffscreenRender_QueriesGlErrorAroundPresent_AsDiagnosticsOnly()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerOffscreenRenderer.cs"));
        var method = ExtractMethod(all, "private static ImpellerSurface? RenderIntoFramebuffer(");

        var presentAt = method.IndexOf("var presented = surface.Present();", StringComparison.Ordinal);
        Assert.True(presentAt > 0);

        // 调用前先排空陈旧错误（否则会把之前命令的错误栽给 Present）。
        var drainAt = method.IndexOf("getError() != GlNoError", StringComparison.Ordinal);
        Assert.True(drainAt >= 0 && drainAt < presentAt, "Present 之前必须先排空陈旧 GL 错误");

        // 调用后再读一次，非零只进诊断。
        var afterAt = method.IndexOf("var glError = getError();", presentAt, StringComparison.Ordinal);
        Assert.True(afterAt > presentAt, "Present 之后必须再读一次 glGetError");
        var errorBlock = ExtractBlock(method, method.IndexOf("if (glError != GlNoError)", afterAt, StringComparison.Ordinal));
        Assert.Contains("ImpellerBackendDiagnostics.Note(\"offscreen-present\"", errorBlock);

        // 诊断不改结论：错误块不得写 reason、不得提前 return（Present 返回码才是判据）。
        Assert.False(Regex.IsMatch(errorBlock, @"(?m)^\s*reason\s*="), "诊断块不得改写 reason");
        Assert.False(Regex.IsMatch(errorBlock, @"(?m)^\s*return\b"), "诊断块不得提前 return");
    }

    // ---- ④ 同批扫描：其它被丢弃的返回值 --------------------------------

    [Fact]
    public void PboUnmap_ReturnIsChecked_BeforeThePixelsArePublished()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerOffscreenRenderer.cs"));
        var method = ExtractMethod(all, "private static void CompleteTicket(");

        // 不再裸调（GLboolean 被丢弃）。
        Assert.False(Regex.IsMatch(method, @"(?m)^\s*pbo\.UnmapBuffer\([^;]*\);\s*$"),
            "不得再有裸调 pbo.UnmapBuffer(...)（GLboolean 必须被接收）");

        var unmapAt = method.IndexOf("var unmapped = pbo.UnmapBuffer(", StringComparison.Ordinal);
        Assert.True(unmapAt >= 0, "glUnmapBuffer 的返回值必须被接收");
        var checkAt = method.IndexOf("IsUnmapSuccess(unmapped)", unmapAt, StringComparison.Ordinal);
        Assert.True(checkAt > unmapAt, "返回值必须被判定");
        var flipAt = method.IndexOf("FlipBottomUpToTopDown(", unmapAt, StringComparison.Ordinal);
        Assert.True(flipAt > checkAt,
            "像素翻转必须在 unmap 判定之后：GL_FALSE 时 staging 内容未定义，不得发布");

        // 失败要收敛成可读异常（票据随后被 catch 标 Failed）。
        var throwAt = method.IndexOf("throw new InvalidOperationException", checkAt, StringComparison.Ordinal);
        Assert.True(throwAt > checkAt);
        Assert.Contains("glUnmapBuffer", method[throwAt..]);
    }

    [Fact]
    public void SyncReadback_ChecksTheReadPixelsEntryPoint_BeforeCallingIt()
    {
        var all = LoadImpellerSource(Path.Combine("Platform", "ImpellerOffscreenRenderer.cs"));
        var method = ExtractMethod(all, "private static void ReadbackSyncLocked(");

        var procAt = method.IndexOf("GetProcAddress(\"glReadPixels\")", StringComparison.Ordinal);
        Assert.True(procAt >= 0);
        var zeroAt = method.IndexOf("IntPtr.Zero", procAt, StringComparison.Ordinal);
        var delegateAt = method.IndexOf("GetDelegateForFunctionPointer", procAt, StringComparison.Ordinal);
        Assert.True(zeroAt > procAt && delegateAt > zeroAt,
            "空指针必须在造委托之前判掉（旧代码直接喂给 GetDelegateForFunctionPointer，调用即崩）");
        Assert.Contains("readPixels(0, 0, size.Width", method);
    }

    [Fact]
    public void NoImpellerSource_DiscardsAPresentReturnCode()
    {
        // 全 src/Avalonia.Impeller 扫描：任何"独立一行的 .Present();"都是失明点。
        // 合法形态只有两种：赋值（var presented = …）或比较（… != 0）。
        var root = FindRepoRoot();
        var srcRoot = Path.Combine(root, "src", "Avalonia.Impeller");
        var bare = new Regex(@"(?m)^[ \t]*[A-Za-z_][A-Za-z0-9_\.]*\.Present\(\);[ \t]*\r?$");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(srcRoot, file);
            if (relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;
            foreach (Match match in bare.Matches(File.ReadAllText(file)))
                offenders.Add($"{relative}: {match.Value.Trim()}");
        }

        Assert.Empty(offenders);
    }

    // ------------------------------------------------------------------
    // 工具（与 L223 / L291 / L335 / L385 同款：源码扫描守装配形状）
    // ------------------------------------------------------------------

    private static string FindRepoRoot() => RepositoryRoot.Root();

    private static string LoadImpellerSource(string relative)
        => File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Avalonia.Impeller", relative));

    /// <summary>花括号配平抽取方法体（含签名）。被抽取的方法里插值字符串花括号都成对。</summary>
    private static string ExtractMethod(string source, string methodSignature)
    {
        var start = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"源码里找不到方法签名：{methodSignature}");
        return ExtractBlock(source, start);
    }

    /// <summary>从 <paramref name="from"/> 起第一个 '{' 开始，花括号配平抽取一个块。</summary>
    private static string ExtractBlock(string source, int from)
    {
        var bodyStart = source.IndexOf('{', from);
        Assert.True(bodyStart > 0, "指定位置之后找不到块起始 '{'");
        var depth = 0;
        for (var i = bodyStart; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source[bodyStart..(i + 1)];
            }
        }

        throw new InvalidOperationException("块的花括号不配平");
    }
}
