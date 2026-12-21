using System.Collections;
using Avalonia.Impeller;
using Avalonia.Platform.Surfaces;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L11（2026-11-23）渲染面完备批次：ImpellerRenderTargetReadiness.IsReady 是
// 组合器在「真调用一次 CreateRenderTarget → 永久持有 NotReady 替身」之外的另一
// 条路（谓词说 false 时组合器走自己的等待分支、每帧重询）。这里钉的是与后端
// 选择无关的契约：
//  * 没有任何可呈现表面时永远不是 ready，且拒绝一定带原因（不能假阳性成环）；
//  * 原因文本必须点名当前呈现种类缺的那件东西（GL=IGlPlatformSurface，
//    Vulkan=平台或原生句柄）——两分支都接受，所以进程级呈现种类的并发改写
//    不会让本用例假红；
//  * 延迟枚举的 surfaces 只被读一遍（组合器每帧调用，谓词不许重复枚举）；
//  * null 视同空，不抛。
// ============================================================================

public class ImpellerRenderTargetReadinessTests
{
    private sealed class CountingSurfaces : IEnumerable<IPlatformRenderSurface>
    {
        private int _enumerations;

        public int Enumerations => _enumerations;

        public IEnumerator<IPlatformRenderSurface> GetEnumerator()
        {
            _enumerations++;
            yield break;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void EmptySurfaces_AreNeverReady_AndTheRefusalNamesTheMissingPiece()
    {
        var ready = ImpellerRenderTargetReadiness.IsReady(
            Array.Empty<IPlatformRenderSurface>(), out var reason);

        Assert.False(ready);
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.True(
            reason.Contains("IGlPlatformSurface", StringComparison.Ordinal) ||
            reason.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("handle", StringComparison.OrdinalIgnoreCase),
            $"the refusal must name what the selected presentation kind is missing: {reason}");
    }

    [Fact]
    public void NullSurfaces_AreTreatedAsEmpty_WithoutThrowing()
    {
        var ready = ImpellerRenderTargetReadiness.IsReady(null, out var reason);

        Assert.False(ready);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void LazySurfaceEnumerable_IsMaterializedExactlyOnce()
    {
        var surfaces = new CountingSurfaces();

        ImpellerRenderTargetReadiness.IsReady(surfaces, out _);

        Assert.Equal(1, surfaces.Enumerations);
    }
}
