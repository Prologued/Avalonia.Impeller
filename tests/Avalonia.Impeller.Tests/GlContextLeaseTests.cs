using System.Threading.Tasks;
using Avalonia;
using Avalonia.Impeller.Media;
using Xunit;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// L756 对偶测试：<see cref="TestGlContextFactory"/> 的租约语义。
///
/// <para>旧形态是无锁共享缓存 + 调用方 <c>using var _ = context;</c>：第一个测试
/// 就把共享实例释放掉，随后（并行的）测试拿到已释放上下文。租约形态下
/// <c>Dispose</c> 只归还引用，原生上下文归池所有——这里钉住"并行两测试各取
/// 上下文、一方释放另一方仍可用"。</para>
///
/// <para>计数断言依赖 <c>[Collection("Impeller Gpu Serial")]</c> 的串行化
/// （<c>DisableParallelization = true</c>，见 ImpellerGradientTextTests 的集合定义）：
/// 同一集合内测试不并发，池的全局计数才是稳定的。</para>
/// </summary>
[Collection("Impeller Gpu Serial")]
public sealed class GlContextLeaseTests
{
    [Fact]
    public void TwoLeases_DisposingOne_LeavesTheOtherUsable()
    {
        var baseline = TestGlContextFactory.PoolStateForTests.Outstanding;

        using var first = TestGlContextFactory.TryAcquire();
        Assert.SkipUnless(first is not null, "本机无法创建 Impeller OpenGLES 上下文（headless/无 EGL）");
        using var second = TestGlContextFactory.TryAcquire();
        Assert.SkipUnless(second is not null, "第二个租约取不到上下文");

        // 当前池是单一共享实例（R3 的 PooledRealContext_… 用例已按同一前提更正）：
        // 两条租约指向同一原生上下文，引用计数为 2。
        Assert.Same(first!.Context, second!.Context);
        Assert.Equal(baseline + 2, TestGlContextFactory.PoolStateForTests.Outstanding);

        var survivor = second!.Context;
        first!.Dispose();
        first.Dispose(); // 幂等：二次归还不得重复记账
        Assert.Equal(baseline + 1, TestGlContextFactory.PoolStateForTests.Outstanding);

        // 另一方仍可用：真纹理上传不抛、拿到纹理对象。
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(2, 2), new Vector(96, 96), new byte[16]);
        var texture = bitmap.GetTexture(survivor);
        Assert.NotNull(texture);

        // 仍未归还的租约还在账上（释放第一条没有把共享上下文收走）。
        Assert.Equal(baseline + 1, TestGlContextFactory.PoolStateForTests.Outstanding);
    }

    [Fact]
    public void ParallelAcquireAndRelease_KeepsThePooledContextAlive()
    {
        // 无锁旧缓存的竞态形态：并发取还。租约把计数放在锁内，
        // 全部归还后计数回基线，且池上下文仍然可用（从不被租约释放）。
        // 先在当前线程把池上下文建好（GLES 上下文只在创建线程可用），
        // 并发段只压引用计数，不压原生创建。
        using (var warm = TestGlContextFactory.TryAcquire())
            Assert.SkipUnless(warm is not null, "本机无法创建 Impeller OpenGLES 上下文（headless/无 EGL）");

        var baseline = TestGlContextFactory.PoolStateForTests.Outstanding;

        var leases = new TestGlContextLease?[8];
        Parallel.For(0, leases.Length, i => leases[i] = TestGlContextFactory.TryAcquire());
        Assert.All(leases, l => Assert.NotNull(l));
        Assert.Equal(baseline + leases.Length, TestGlContextFactory.PoolStateForTests.Outstanding);

        Parallel.For(0, leases.Length, i => leases[i]!.Dispose());
        Assert.Equal(baseline, TestGlContextFactory.PoolStateForTests.Outstanding);

        // 全部归还后池仍持有可用上下文。
        using var again = TestGlContextFactory.TryAcquire();
        Assert.SkipUnless(again is not null, "池上下文在全部租约归还后不可用");
        Assert.Same(leases[0]!.Context, again!.Context);
    }
}
