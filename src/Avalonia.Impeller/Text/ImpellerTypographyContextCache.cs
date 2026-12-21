using System;
using System.Collections.Generic;
using NImpeller;

namespace Avalonia.Impeller.Text;

/// <summary>
///     进程级 <see cref="ImpellerTypographyContext"/> 单例与字体注册账本。
///     impeller.h 明示 TypographyContext **非线程安全**（“Unlike graphics context,
///     typograhy contexts are not thread-safe”），因此所有对该上下文的使用（建段落、
///     查询度量）都必须经 <see cref="WithContext"/> 在同一把锁下进行。
///     字体数据用 <see cref="ImpellerUnmanagedMemory"/> 拷入非托管内存后**永不释放**：
///     impeller.h 警告注册字体的 release 回调可能在上下文销毁之后仍不被调用，
///     进程生命周期内持有是 C SDK 下唯一安全的策略。
///     <para>
///         R4 上限与“失效”语义（诚实版）：C API **没有** UnregisterFont——注册即
///         永久，真正的失效不存在。可守的是最坏内存：<see cref="MaxRegisteredFonts"/>
///         封顶注册 face 数（默认 96），满了之后 <see cref="TryRegisterFont"/> 拒收
///         新别名并计数（<see cref="RefusedRegistrations"/>）——整形/绘制退回已注册
///         集合内的字体（Impeller 段落栈对缺失家族的既有行为），进程不因字体漫游
///         无界膨胀。同别名重复注册仍然幂等。
///     </para>
/// </summary>
public static class ImpellerTypographyContextCache
{
    private static readonly object Gate = new();
    private static readonly List<ImpellerUnmanagedMemory> PinnedFontData = new();
    private static readonly HashSet<string> RegisteredAliases = new(StringComparer.Ordinal);
    private static ImpellerTypographyContext? _context;

    /// <summary>注册 face 数上限（默认 96；测试可调小）。已注册数达到上限后新别名被拒收。</summary>
    public static int MaxRegisteredFonts { get; set; } = 96;

    /// <summary>当前已注册别名数（诊断/测试）。</summary>
    public static int RegisteredCount
    {
        get
        {
            lock (Gate)
            {
                return RegisteredAliases.Count;
            }
        }
    }

    /// <summary>因上限被拒收的注册次数（诊断；非零说明工作集超过了上限）。</summary>
    public static int RefusedRegistrations { get; private set; }

    /// <summary>最近一次上限拒收的别名（诊断；null = 无）。</summary>
    public static string? LastRefusedAlias { get; private set; }

    /// <summary>进程唯一的 TypographyContext；创建失败（原生库缺失/初始化失败）抛出。</summary>
    public static ImpellerTypographyContext Context
    {
        get
        {
            lock (Gate)
            {
                return _context ??= ImpellerTypographyContext.New()
                    ?? throw new InvalidOperationException(
                        "ImpellerTypographyContextNew returned null — Impeller 原生文本栈不可用。");
            }
        }
    }

    /// <summary>
    ///     把一份字体数据注册进进程 TypographyContext，别名（family alias）为
    ///     ParagraphStyle 引用该字体的唯一途径（impeller.h：别名非空时段落样式必须用
    ///     别名而非字体内置家族名）。同一别名重复注册是幂等的（返回 true）。
    ///     数据无效（Impeller 拒收）或已达 <see cref="MaxRegisteredFonts"/> 上限
    ///     返回 false；调用方应据此放弃该字体。
    /// </summary>
    public static bool TryRegisterFont(byte[] fontData, string alias)
    {
        if (string.IsNullOrEmpty(alias))
            return false;
        if (fontData is null || fontData.Length == 0)
            return false;

        lock (Gate)
        {
            if (RegisteredAliases.Contains(alias))
                return true;

            if (RegisteredAliases.Count >= MaxRegisteredFonts)
            {
                RefusedRegistrations++;
                LastRefusedAlias = alias;
                return false; // 上限拒收：调用方退回已注册集合（诚实降级，见类注释）。
            }

            var context = Context; // 已在锁内
            ImpellerUnmanagedMemory memory;
            try
            {
                memory = new ImpellerUnmanagedMemory(fontData);
            }
            catch (Exception)
            {
                return false;
            }

            bool ok;
            try
            {
                ok = context.RegisterFont(memory, alias);
            }
            catch (Exception)
            {
                memory.Dispose();
                return false;
            }

            if (!ok)
            {
                memory.Dispose();
                return false;
            }

            // 见类注释：回调可能永不触发，内存钉死在进程生命周期内。
            PinnedFontData.Add(memory);
            RegisteredAliases.Add(alias);
            return true;
        }
    }

    /// <summary>别名是否已注册（诊断/测试用）。</summary>
    public static bool IsRegistered(string alias)
    {
        lock (Gate)
        {
            return RegisteredAliases.Contains(alias);
        }
    }

    /// <summary>在上下文锁内执行段落构建/查询——TypographyContext 非线程安全的唯一正确入口。</summary>
    public static T WithContext<T>(Func<ImpellerTypographyContext, T> action)
    {
        lock (Gate)
        {
            return action(Context);
        }
    }
}
