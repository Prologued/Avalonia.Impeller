using Xunit;

using DashStudio.Tests;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L291（2026-12-17 车道 L291-impeller-7）——Vulkan 重建路径失败记账的收口门禁。
//
// 对齐 L223 留下的两个形状（headless 无 Vulkan，运行时证不了，用源码扫描守装配，
// 与 DLifecycleGuardTests / ImpellerOwnershipAndFenceTests 同一手法）：
//
//   ① RebuildSwapchain 的旧链 Dispose 失败：异常此前会绕过 BeginFrame 的
//      NoteFrameFailure 记账，且 _swapchain 仍指向半释放对象。现在必须在
//      try 内、字段在 finally 里清空。
//   ② RebuildSwapchain 的"新链返回 null"分支：销毁 VkSurfaceKHR 失败会绕过
//      记账并把句柄留在字段里。现在必须兜住异常、finally 放弃句柄、返回 false。
//   ③ ImpellerVulkanFrame.Dispose：Present 抛异常时 surface 释放必须在 finally
//      里（不漏），且异常进 device-lost 账本后照旧上抛。
// ============================================================================

public sealed class ImpellerOwnershipClosureTests
{
    [Fact]
    public void RebuildSwapchain_OldChainDisposeFailure_IsContainedAndFieldCleared()
    {
        var rebuild = ExtractMethod(VulkanSurfaceSource(), "private bool RebuildSwapchain(");
        var oldDispose = rebuild.IndexOf("_swapchain?.Dispose()", StringComparison.Ordinal);
        Assert.True(oldDispose >= 0, "重建必须先 Dispose 旧链（所有权事实 ①）");

        var tryIndex = rebuild.LastIndexOf("try", oldDispose, StringComparison.Ordinal);
        var catchIndex = rebuild.IndexOf("catch", oldDispose, StringComparison.Ordinal);
        var finallyIndex = rebuild.IndexOf("finally", oldDispose, StringComparison.Ordinal);
        var clearIndex = rebuild.IndexOf("_swapchain = null;", finallyIndex, StringComparison.Ordinal);

        Assert.True(tryIndex >= 0 && tryIndex < oldDispose, "旧链 Dispose 必须在 try 内（异常不得裸穿）");
        Assert.True(catchIndex > oldDispose, "旧链 Dispose 失败必须有 catch 收敛");
        Assert.True(finallyIndex > catchIndex, "收敛后必须有 finally");
        Assert.True(clearIndex > finallyIndex, "字段清空必须在 finally 里（异常路径也不留半释放引用）");
    }

    [Fact]
    public void RebuildSwapchain_NullResultDestroyFailure_DropsHandleAndStillFails()
    {
        var rebuild = ExtractMethod(VulkanSurfaceSource(), "private bool RebuildSwapchain(");
        var nullBranch = rebuild.IndexOf("if (rebuilt is null)", StringComparison.Ordinal);
        Assert.True(nullBranch >= 0, "找不到\"新链返回 null\"分支");

        var block = rebuild[nullBranch..];
        var destroyIndex = block.IndexOf("DestroySurfaceKHR", StringComparison.Ordinal);
        Assert.True(destroyIndex >= 0, "未消费的 surface 必须被销毁（否则每次漏一个句柄）");

        var catchIndex = block.IndexOf("catch", destroyIndex, StringComparison.Ordinal);
        var finallyIndex = block.IndexOf("finally", destroyIndex, StringComparison.Ordinal);
        var clearIndex = block.IndexOf("_surfaceKhr = IntPtr.Zero;", destroyIndex, StringComparison.Ordinal);
        Assert.True(catchIndex > destroyIndex, "销毁失败必须兜住（不得绕过失败记账）");
        Assert.True(finallyIndex > destroyIndex && clearIndex > finallyIndex,
            "句柄放弃必须在 finally 里（销毁失败也不留可被二次销毁的引用）");
    }

    [Fact]
    public void VulkanFrameDispose_ReleasesSurface_WhenPresentThrows()
    {
        var all = VulkanSurfaceSource();
        var frameClass = all[all.IndexOf("public sealed class ImpellerVulkanFrame", StringComparison.Ordinal)..];
        var dispose = ExtractMethod(frameClass, "public void Dispose()");

        var presentIndex = dispose.IndexOf("surface.Present()", StringComparison.Ordinal);
        var finallyIndex = dispose.IndexOf("finally", StringComparison.Ordinal);
        var surfaceDisposeIndex = dispose.IndexOf("surface.Dispose()", StringComparison.Ordinal);
        Assert.True(presentIndex >= 0, "帧租约必须在 Dispose 时 present");
        Assert.True(finallyIndex > presentIndex, "surface 释放必须在 finally 里（present 抛异常也不能漏）");
        Assert.True(surfaceDisposeIndex > finallyIndex, "surface.Dispose 必须落在 finally 段内");

        // 异常不得被吞：记账后照旧上抛（渲染目标把它收敛成 NotReady）。
        Assert.Contains("NotePresentFailureThrew", dispose);
        Assert.Contains("throw;", dispose);
    }

    // ------------------------------------------------------------------
    // 工具（与 L223 / DLifecycleGuardTests 同款：源码扫描守装配形状）
    // ------------------------------------------------------------------

    private static string VulkanSurfaceSource()
    {
        var dir = new DirectoryInfo(RepositoryRoot.Root());
        if (dir is null)
            throw new InvalidOperationException("找不到仓库根（src/Avalonia.Impeller 不在任何祖先目录下）");
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "Avalonia.Impeller", "Platform",
            "ImpellerVulkanWindowSurface.cs"));
    }

    /// <summary>花括号配平抽取方法体（含签名）。被抽取的方法里插值字符串花括号都成对。</summary>
    private static string ExtractMethod(string source, string methodSignature)
    {
        var start = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"源码里找不到方法签名：{methodSignature}");
        var bodyStart = source.IndexOf('{', start);
        Assert.True(bodyStart > 0, $"签名后找不到方法体：{methodSignature}");
        var depth = 0;
        for (var i = bodyStart; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source[start..(i + 1)];
            }
        }

        throw new InvalidOperationException($"方法体花括号不配平：{methodSignature}");
    }
}
