using System;
using System.Collections.Generic;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L843（2026-12-19）EGL current 语义探针的纯逻辑核心。
//
// 背景：L823 的 OwnedRealContexts_IsolateTextures_AndEvictionReuploads 只证
// 实例身份与缓存记账；同一线程上两个 GLES context 的 current 归属由 Impeller
// reactor 内部管理，公开 C API（impeller.h）没有 MakeCurrent/GetCurrent 接缝，
// 静态无法证明。L823 §5.1 登记 1 要求 EGL 级证据（eglGetCurrentContext 前后
// 对比或像素回读）。
//
// 本文件只放 GPU-free 的部分：EGL current 的 API 序列模型 + 观察值分类器。
// 真机探针（解析 eglGetCurrentContext、建两条 EGL 上下文、真上传）在
// EglCurrentSemanticsProbeTests.cs，无 EGL/GPU 时 Skip。
//
// 为什么先建模：探针的结论完全取决于"看到什么句柄组合算重绑、算什么"。
// 这段判读逻辑若只存在真机测试里，headless 机器永远跑不到它，读错也无人
// 发现。模型测试把判读规则钉死在纯 CPU 上，真机部分只负责取证。
// ============================================================================

/// <summary>
/// 连续两次上传之后的 current 观察值分类（L843）。
///
/// <para><b>为什么要单独成表</b>：<c>eglGetCurrentContext</c> 只回答"此刻是谁"，
/// 不回答"上传期间是谁"。所以判读必须先把观察值归成有限的几种形状，每种形状
/// 对应一个诚实的结论等级，而不是让每个调用点各自解释一遍数字。</para>
/// </summary>
public enum EglCurrentSequenceVerdict
{
    /// <summary>两次上传后的 current 都非零、且都落在探针自己的两条上下文上（不同值）：
    /// current 在两次上传之间发生了变化，支持"按上下文重绑"。</summary>
    RebindsPerContext,

    /// <summary>两次上传后的 current 相同且非零：第二次上传与第一次发生在同一上下文下，
    /// 跨上下文隔离不可能成立。</summary>
    StuckOnSingleContext,

    /// <summary>两次上传后都没有留下 current（0/0）：current 观察无法裁决，
    /// 只能由单独的 GL 命名空间证人负责。</summary>
    NoCurrentLeftBehind,

    /// <summary>观察值不足以归因（句柄缺失/相同、或落在探针上下文之外）。</summary>
    Indeterminate,
}

/// <summary>
/// 把两次上传后的 current 句柄归成 <see cref="EglCurrentSequenceVerdict"/>。
///
/// <para>纯函数，无平台依赖；判据表由 <c>EglCurrentSemanticsProbeTests</c>
/// 的模型测试钉死。真机探针只负责把观察值喂进来，不另写解释逻辑。</para>
///
/// <para><b>归因规则</b>：只有"两次观察都非零、互不相同、且都等于探针已知的一条
/// 上下文句柄"才算 <see cref="EglCurrentSequenceVerdict.RebindsPerContext"/>。
/// 一次非零一次为零（例如 A 之后留下 current、B 之后被释放）不算——它无法区分
/// "B 上传时绑了 B 再释放"与"B 上传复用了 A 再释放"。</para>
/// </summary>
internal static class EglCurrentSequenceClassifier
{
    public static EglCurrentSequenceVerdict Classify(
        ulong handleA,
        ulong handleB,
        ulong currentAfterUploadA,
        ulong currentAfterUploadB)
    {
        // 基线不可用：探针没有两条可区分的上下文，任何比较都没有意义。
        if (handleA == 0 || handleB == 0 || handleA == handleB)
            return EglCurrentSequenceVerdict.Indeterminate;

        if (currentAfterUploadA == 0 && currentAfterUploadB == 0)
            return EglCurrentSequenceVerdict.NoCurrentLeftBehind;

        if (currentAfterUploadA == currentAfterUploadB)
            return EglCurrentSequenceVerdict.StuckOnSingleContext;

        var attributable =
            (currentAfterUploadA == handleA || currentAfterUploadA == handleB) &&
            (currentAfterUploadB == handleA || currentAfterUploadB == handleB);
        return attributable
            ? EglCurrentSequenceVerdict.RebindsPerContext
            : EglCurrentSequenceVerdict.Indeterminate;
    }
}

/// <summary>
/// EGL current 语义的纯 CPU 模型（L843 GPU-free 部分）。
///
/// <para>它只建模与本探针判据相关的三条语义：
/// <list type="number">
/// <item>current 是<b>每线程</b>的状态：同一线程最后一次 MakeCurrent 生效；</item>
/// <item>对象名是<b>每上下文</b>的命名空间：两个上下文各自从 1 开始，同名不等于同对象；</item>
/// <item>没有 current 上下文时创建对象是错误（不是静默落在别处）。</item>
/// </list>
/// 模型不是 EGL 的完整规范实现（没有 surface、引用计数、错误码），它存在的意义是
/// 把"正确语义下应该看到什么"写成可断言的东西，供真机观察值对照。</para>
/// </summary>
internal sealed class EglCurrentModel
{
    private readonly Dictionary<int, int> _currentByThread = new();

    // context id -> (对象名 -> 全局唯一对象 id)。对象名只在命名空间内唯一：
    // 两个上下文可以各有一个叫 1 的纹理，它们是不同的对象。
    private readonly Dictionary<int, Dictionary<int, int>> _objectsByContext = new();

    private int _nextObjectId;

    /// <summary>把 <paramref name="contextId"/> 设为 <paramref name="threadId"/> 的 current。</summary>
    public void MakeCurrent(int threadId, int contextId)
        => _currentByThread[threadId] = contextId;

    /// <summary>该线程当前的 current 上下文；0 表示没有。</summary>
    public int CurrentContext(int threadId)
        => _currentByThread.TryGetValue(threadId, out var contextId) ? contextId : 0;

    /// <summary>
    /// 在当前上下文里创建一个纹理对象并返回它的对象名。每个上下文的命名空间
    /// 独立、从 1 开始分配（与 GL 的"名字在命名空间内唯一"一致）。
    /// </summary>
    public int CreateTexture(int threadId)
    {
        var contextId = CurrentContext(threadId);
        if (contextId == 0)
            throw new InvalidOperationException("没有 current 上下文，无法创建纹理对象");

        if (!_objectsByContext.TryGetValue(contextId, out var names))
            _objectsByContext[contextId] = names = new Dictionary<int, int>();

        var name = 1;
        while (names.ContainsKey(name))
            name++;
        names[name] = ++_nextObjectId;
        return name;
    }

    /// <summary>
    /// 在 <paramref name="contextId"/> 的命名空间里把对象名解析成全局唯一的对象 id；
    /// 名字在该命名空间不存在时为 null。
    /// </summary>
    public int? ResolveObject(int contextId, int name)
        => _objectsByContext.TryGetValue(contextId, out var names) && names.TryGetValue(name, out var id)
            ? id
            : null;
}
