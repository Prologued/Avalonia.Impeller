using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using NImpeller;

namespace Avalonia.Impeller.Tests;

/// <summary>
/// Owned 多上下文工厂（L823，2026-12-19）。
///
/// <para><b>为什么需要它</b>：<see cref="TestGlContextFactory"/> 是进程级
/// <b>单</b>上下文池（L756 租约化）——两条租约永远指向同一个
/// <see cref="ImpellerContext"/> 实例，所以「两个 context 各自一份纹理」这条
/// 跨上下文隔离语义无法用它验证（L806 报告 §5.1 登记 1）。本工厂让<b>每条租约
/// 拥有一个独立的 ImpellerContext</b>，与单池路径完全分离（不改
/// <see cref="TestGlContextFactory"/> 的池化语义，两套池互不可见）。</para>
///
/// <para><b>线程约束是设计的第一条</b>：impeller.h 声明 GLES 上下文只能在
/// 创建线程上创建、使用、回收。所以池按<b>托管线程 id</b> 分槽：
/// <list type="bullet">
/// <item>取租约时先看当前线程的槽里有没有空闲上下文，有就复用（同线程复用不重
/// 建）；没有就在<b>当前线程</b>新建。</item>
/// <item>归还时若仍在创建线程：槽已有一个空闲上下文、或全局存活数超过上限，
/// 就<b>当场在该线程</b>回收（Dispose）；否则放回槽里等下一次复用。</item>
/// <item>在别的线程归还：<b>绝不</b>在那条线程上碰原生销毁，只把句柄记回
/// 创建者的槽里（<c>CrossThreadReturns</c> 诊断 +1），等创建线程下次取/还时
/// 回收。这是唯一安全的做法——跨线程销毁 GLES 上下文是 UB。</item>
/// </list>
/// 进程退出时空闲上下文有意不回收（与产品 ImpellerOffscreenRenderer、L13 自有链
/// 同政策：EGL display 的终止会毒化进程共享的原生 display，测试进程生命周期内
/// 留着更安全）。永久驻留量被全局上限（默认 4）约束：一旦超过，之后每次归还都
/// 在自己的线程上回收，不会无界增长。</para>
///
/// <para><b>与现有单池路径的关系</b>：独立的静态 <see cref="Shared"/> 实例、
/// 独立的租约类型；<see cref="TestGlContextFactory"/> 一字未改。两套池各自
/// 记账，互不归还。</para>
///
/// <para><b>未证语义（诚实边界）</b>：同一线程上两个 GLES context 的
/// current 归属由 Impeller reactor 内部管理，本工厂没有 MakeCurrent 接缝可操作。
/// 若 reactor 不按 context 重绑 current，第二次上传可能落进第一个 context 的
/// GL 命名空间而实例身份仍然不同——身份/缓存断言探测不到这一层。用它的测试
/// 必须把这一点写进残余未知，不能宣称「GPU 侧隔离已证明」。</para>
/// </summary>
internal sealed class OwnedGlContextFactory
{
    /// <summary>全局存活上下文上限（超过后归还即回收，见类型注释）。</summary>
    internal const int DefaultMaxLiveContexts = 4;

    private readonly object _gate = new();
    private readonly Dictionary<int, ThreadSlot> _slots = new();
    private readonly int _maxLiveContexts;
    private readonly Func<OwnedContextHandle?> _create;

    private int _liveContexts;
    private int _outstandingLeases;
    private int _crossThreadReturns;

    internal OwnedGlContextFactory(int maxLiveContexts, Func<OwnedContextHandle?> create)
    {
        if (maxLiveContexts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxLiveContexts));
        _maxLiveContexts = maxLiveContexts;
        _create = create;
    }

    /// <summary>进程共享实例：真实平台创建，默认上限。</summary>
    public static OwnedGlContextFactory Shared { get; } =
        new(DefaultMaxLiveContexts, CreatePlatformContext);

    private sealed class ThreadSlot
    {
        public ThreadSlot(int ownerThreadId) => OwnerThreadId = ownerThreadId;

        public int OwnerThreadId { get; }

        /// <summary>归这条线程所有、当前无人租用的上下文（可复用）。</summary>
        public List<OwnedContextHandle> Idle { get; } = new();
    }

    private ThreadSlot GetSlotLocked(int threadId)
    {
        if (!_slots.TryGetValue(threadId, out var slot))
            _slots[threadId] = slot = new ThreadSlot(threadId);
        return slot;
    }

    /// <summary>
    /// 取一条 owned 租约。平台上下文创建失败时返回 null（调用方照旧走 Skip
    /// 分支）。创建与计数都在锁内；上下文只在<b>当前线程</b>创建。
    /// </summary>
    public OwnedGlContextLease? TryAcquire()
    {
        var threadId = Environment.CurrentManagedThreadId;
        lock (_gate)
        {
            var slot = GetSlotLocked(threadId);
            OwnedContextHandle handle;
            if (slot.Idle.Count > 0)
            {
                handle = slot.Idle[^1];
                slot.Idle.RemoveAt(slot.Idle.Count - 1);
            }
            else
            {
                var created = _create();
                if (created is null)
                    return null;
                handle = created.Value;
                _liveContexts++;
            }

            _outstandingLeases++;
            return new OwnedGlContextLease(this, handle, threadId);
        }
    }

    /// <summary>
    /// 租约归还。只在创建线程上回收原生上下文；异线程归还不碰原生销毁，
    /// 句柄记回创建者的槽（见类型注释）。
    /// </summary>
    internal void Return(OwnedContextHandle handle, int ownerThreadId)
    {
        Action? reclaim = null;
        lock (_gate)
        {
            _outstandingLeases--;
            var slot = GetSlotLocked(ownerThreadId);
            if (Environment.CurrentManagedThreadId != ownerThreadId)
            {
                _crossThreadReturns++;
                slot.Idle.Add(handle); // 原生回收推迟到创建线程
                return;
            }

            if (_liveContexts > _maxLiveContexts || slot.Idle.Count > 0)
            {
                _liveContexts--;
                reclaim = handle.Dispose; // 锁外回收：Dispose 可能进 GL
            }
            else
            {
                slot.Idle.Add(handle);
            }
        }

        reclaim?.Invoke();
    }

    /// <summary>池状态诊断（测试断言用；读取时加锁）。</summary>
    internal OwnedPoolState PoolStateForTests
    {
        get
        {
            lock (_gate)
            {
                var idle = 0;
                foreach (var slot in _slots.Values)
                    idle += slot.Idle.Count;
                return new OwnedPoolState(
                    Live: _liveContexts,
                    Outstanding: _outstandingLeases,
                    Idle: idle,
                    ThreadSlots: _slots.Count,
                    CrossThreadReturns: _crossThreadReturns);
            }
        }
    }

    private static OwnedContextHandle? CreatePlatformContext()
    {
        try
        {
            // 与 TestGlContextFactory 同一条解析链（平台可得性同源：单池能建，
            // owned 池也能建；headless 下两边都返回 null → 测试 Skip）。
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
                    return new OwnedContextHandle(context, context.Dispose);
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
/// 一个 owned 上下文句柄：上下文 + 它的唯一回收动作。生产句柄的
/// <see cref="Dispose"/> 就是 <see cref="Context"/>.Dispose；记账测试注入伪造
/// 上下文与记录式回收动作（零 native 调用）。
/// </summary>
internal readonly record struct OwnedContextHandle(ImpellerContext Context, Action Dispose);

/// <summary>池状态快照（诊断/测试）。</summary>
internal readonly record struct OwnedPoolState(
    int Live,
    int Outstanding,
    int Idle,
    int ThreadSlots,
    int CrossThreadReturns);

/// <summary>
/// 一条 owned GL 上下文租约。持有期间该上下文不被别人复用；
/// <see cref="Dispose"/> 幂等，把句柄交还工厂（回收规则见工厂类型注释）。
/// 不要对 <see cref="Context"/> 本身调用 Dispose。
/// </summary>
internal sealed class OwnedGlContextLease : IDisposable
{
    private OwnedGlContextFactory? _owner;
    private readonly OwnedContextHandle _handle;
    private readonly int _ownerThreadId;
    private int _returned;

    internal OwnedGlContextLease(OwnedGlContextFactory owner, OwnedContextHandle handle, int ownerThreadId)
    {
        _owner = owner;
        _handle = handle;
        _ownerThreadId = ownerThreadId;
    }

    /// <summary>租约期间独占的上下文（只读；不要释放它）。</summary>
    public ImpellerContext Context => _handle.Context;

    /// <summary>创建该上下文的托管线程 id（线程亲和诊断用）。</summary>
    public int OwnerThreadId => _ownerThreadId;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _returned, 1) == 0)
            _owner?.Return(_handle, _ownerThreadId);
        _owner = null;
    }
}
