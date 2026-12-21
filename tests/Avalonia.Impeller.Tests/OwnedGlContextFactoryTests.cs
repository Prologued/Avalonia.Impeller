using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Threading;
using NImpeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// L823：<see cref="OwnedGlContextFactory"/> 的池记账与线程约束测试。
///
/// <para>全部用伪造上下文（<see cref="FormatterServices.GetUninitializedObject"/>
/// 造 ImpellerContext 身份实例）+ 记录式回收动作，零 native 调用——所以这些用例
/// 在任何机器上都跑，不依赖 GPU/EGL。真实 GL 的跨上下文隔离在
/// <c>R3TextureCacheRealContextTests.OwnedRealContexts_IsolateTextures_AndEvictionReuploads</c>
/// （能力门控）。伪造实例的任何成员访问都会炸（_handle=null），这本身就是约束：
/// 工厂只把上下文当身份键，从不触碰其本体。</para>
/// </summary>
public sealed class OwnedGlContextFactoryTests
{
    private static OwnedContextHandle FakeHandle(ConcurrentQueue<string> reclaimLog)
    {
        var context = (ImpellerContext)FormatterServices.GetUninitializedObject(typeof(ImpellerContext));
        return new OwnedContextHandle(
            context,
            () => reclaimLog.Enqueue($"dispose@{Environment.CurrentManagedThreadId}"));
    }

    private static OwnedGlContextFactory NewFactory(
        ConcurrentQueue<string> reclaimLog, out StrongBox<int> created, int maxLive = 4)
    {
        var counter = new StrongBox<int>(0);
        created = counter;
        return new OwnedGlContextFactory(maxLive, () =>
        {
            counter.Value++;
            return FakeHandle(reclaimLog);
        });
    }

    [Fact]
    public void ConcurrentLeases_AreDistinctInstances_AndCounted()
    {
        var log = new ConcurrentQueue<string>();
        var factory = NewFactory(log, out var created);

        using var first = factory.TryAcquire();
        using var second = factory.TryAcquire();
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first!.Context, second!.Context); // owned：两条租约不共享
        Assert.Equal(2, created.Value);
        Assert.Equal(new OwnedPoolState(Live: 2, Outstanding: 2, Idle: 0, ThreadSlots: 1, CrossThreadReturns: 0),
            factory.PoolStateForTests);
    }

    [Fact]
    public void SequentialLease_ReusesIdleContext_WithoutReclaim()
    {
        var log = new ConcurrentQueue<string>();
        var factory = NewFactory(log, out var created);

        ImpellerContext context;
        using (var first = factory.TryAcquire())
        {
            Assert.NotNull(first);
            context = first!.Context;
        }

        using var again = factory.TryAcquire();
        Assert.NotNull(again);
        Assert.Same(context, again!.Context); // 同线程复用，不重建
        Assert.Equal(1, created.Value);
        Assert.Empty(log); // 未超上限，不回收
    }

    [Fact]
    public void ReleaseOverCap_ReclaimsOnTheReleasingThread()
    {
        var log = new ConcurrentQueue<string>();
        var factory = NewFactory(log, out _, maxLive: 1);

        var first = factory.TryAcquire()!;
        var second = factory.TryAcquire()!;
        first.Dispose(); // live=2 > cap=1 → 当场在本线程回收
        Assert.Single(log);
        Assert.Equal($"dispose@{Environment.CurrentManagedThreadId}", log.ToArray()[0]);
        Assert.Equal(1, factory.PoolStateForTests.Live);

        second.Dispose(); // live=1 不超限，槽内留作复用
        Assert.Single(log);
        Assert.Equal(1, factory.PoolStateForTests.Idle);

        using var third = factory.TryAcquire();
        Assert.Same(second.Context, third!.Context);
    }

    [Fact]
    public void DifferentThreads_GetDistinctContexts_AndKeepSeparateSlots()
    {
        var log = new ConcurrentQueue<string>();
        var factory = NewFactory(log, out _);

        using var mainLease = factory.TryAcquire();
        Assert.NotNull(mainLease);

        ImpellerContext? workerContext = null;
        var worker = new Thread(() =>
        {
            using var lease = factory.TryAcquire();
            workerContext = lease?.Context;
        });
        worker.Start();
        worker.Join();

        Assert.NotNull(workerContext);
        Assert.NotSame(mainLease!.Context, workerContext); // 线程各建各的
        var state = factory.PoolStateForTests;
        Assert.Equal(2, state.ThreadSlots);
        Assert.Equal(1, state.Idle); // worker 归还的上下文留在 worker 槽里
    }

    [Fact]
    public void CrossThreadReturn_DefersReclaimToOwnerThread()
    {
        var log = new ConcurrentQueue<string>();
        var factory = NewFactory(log, out _);

        OwnedGlContextLease? lease = null;
        var workerThreadId = 0;
        using var acquired = new ManualResetEventSlim();
        using var returnDone = new ManualResetEventSlim();

        var worker = new Thread(() =>
        {
            workerThreadId = Environment.CurrentManagedThreadId;
            lease = factory.TryAcquire();
            acquired.Set();
            returnDone.Wait();
        });
        worker.Start();
        acquired.Wait();

        // 在别的线程归还：不得在此线程碰原生销毁（GLES 线程亲和）。
        lease!.Dispose();
        Assert.Empty(log);
        var state = factory.PoolStateForTests;
        Assert.Equal(1, state.CrossThreadReturns);
        Assert.Equal(0, state.Outstanding);
        Assert.Equal(1, state.Idle);

        returnDone.Set();
        worker.Join();

        // 句柄记在创建者的槽里（ThreadSlots=1，owner 是 worker），等它下次取用。
        Assert.Equal(1, factory.PoolStateForTests.ThreadSlots);
        Assert.Equal(1, factory.PoolStateForTests.Idle);
        Assert.Empty(log);
        Assert.NotEqual(Environment.CurrentManagedThreadId, workerThreadId);
    }

    [Fact]
    public void LeaseDispose_IsIdempotent()
    {
        var log = new ConcurrentQueue<string>();
        var factory = NewFactory(log, out var created);

        var lease = factory.TryAcquire()!;
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(1, created.Value);
        Assert.Equal(0, factory.PoolStateForTests.Outstanding);
        Assert.Equal(1, factory.PoolStateForTests.Idle);
    }

    [Fact]
    public void TryAcquire_ReturnsNull_WhenCreatorFails()
    {
        var factory = new OwnedGlContextFactory(4, () => null);
        Assert.Null(factory.TryAcquire());
        Assert.Equal(0, factory.PoolStateForTests.Live);
    }
}
