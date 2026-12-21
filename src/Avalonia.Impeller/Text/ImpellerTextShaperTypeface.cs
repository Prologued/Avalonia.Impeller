using System;
using Avalonia.Media;
using NImpeller;

namespace Avalonia.Impeller.Text;

/// <summary>
///     <see cref="ITextShaperTypeface"/> 的 Impeller 实现：把一个 Avalonia
///     <see cref="GlyphTypeface"/> 背后的字体字节注册进进程 TypographyContext，
///     并携带 ParagraphStyle 需要的身份（家族别名、字重、斜体）。
///     <para>
///         P0-4（2026-11-18）：别名是 <c>avimp:&lt;family&gt;#&lt;weight&gt;;&lt;style&gt;</c>
///         ——**每张脸一个**，不是每家族一个。旧实现按家族名生成别名，而
///         <see cref="ImpellerTypographyContextCache.TryRegisterFont"/> 对重复别名是
///         幂等的（返回 true 但不重新注册）；于是同族的第二张脸（Regular 之后注册
///         Bold/Italic）拿到同一个别名、注册被静默跳过，ParagraphStyle 再按
///         weight/style 请求时 Impeller 只剩第一张可挑——粗体/斜体**静默退化成
///         Regular**（审计 H-4）。唯一别名让每张脸都真的进 TypographyContext，
///         ParagraphStyle 的 weight/style 才有效。
///     </para>
///     <para>
///         别名生成是纯函数 <see cref="BuildAlias"/>/<see cref="Sanitize"/>，被
///         测试直接钉住（同族不同 weight/style 必须给出不同别名）。
///     </para>
///     注册失败（原生侧拒收）会让该别名缺席——整形/绘制退回 TypographyContext
///     里已注册的其它字体（Impeller 段落栈对缺失家族的既有行为），不抛异常。
/// </summary>
public sealed class ImpellerTextShaperTypeface : ITextShaperTypeface
{
    /// <summary>Impeller ParagraphStyle 引用注册字体用的别名前缀。</summary>
    public const string AliasPrefix = "avimp:";

    private ImpellerTextShaperTypeface(string alias, FontWeight weight, FontStyle style)
    {
        Alias = alias;
        Weight = weight;
        Style = style;
    }

    internal ImpellerTextShaperTypeface(GlyphTypeface glyphTypeface)
        : this(
            BuildAlias(glyphTypeface.FamilyName, glyphTypeface.Weight, glyphTypeface.Style),
            glyphTypeface.Weight,
            glyphTypeface.Style)
    {
        if (glyphTypeface.PlatformTypeface is ImpellerPlatformTypeface impeller)
        {
            _ = ImpellerTypographyContextCache.TryRegisterFont(impeller.FontData, Alias);
        }
        else
        {
            // 非 Impeller 来源的平台 typeface（理论上不会出现于本后端）：仍尽力把
            // 流注册进去，保证整形与度量来自同一份字体数据。
            if (glyphTypeface.PlatformTypeface.TryGetStream(out var stream))
            {
                using var ms = new System.IO.MemoryStream();
                stream.CopyTo(ms);
                _ = ImpellerTypographyContextCache.TryRegisterFont(ms.ToArray(), Alias);
            }
        }
    }

    /// <summary>
    ///     face 的唯一别名：<c>avimp:&lt;净化家族名&gt;#&lt;weight 数值&gt;;&lt;style&gt;</c>。
    ///     weight 用 Avalonia 的数值（100..900 百分值，非枚举名——枚举名大小写
    ///     与未来别名不会漂移），style 用 <see cref="FontStyle"/> 的枚举名。
    ///     同族同 weight 同 style 的两份字节会得到同一别名（这是对的：它们语义上
    ///     是同一张脸，注册一次就够）。
    /// </summary>
    public static string BuildAlias(string? familyName, FontWeight weight, FontStyle style) =>
        $"{AliasPrefix}{Sanitize(familyName)}#{NumericWeight(weight)};{style}";

    /// <summary>Impeller 家族别名（"avimp:family#weight;style"）。</summary>
    public string Alias { get; }

    /// <summary>face 的 Avalonia 字重。</summary>
    public FontWeight Weight { get; }

    /// <summary>face 的 Avalonia 字体样式。</summary>
    public FontStyle Style { get; }

    /// <summary>映射到 Impeller 的字重档位（kImpellerFontWeight100..900 → 0..8）。</summary>
    public ImpellerFontWeight ImpellerWeight
    {
        get
        {
            // Avalonia FontWeight 枚举值即 100..900 的百分值（反射核实）；
            // 档位外（如 350 SemiLight）就近吸附到百位档。
            var w = Math.Clamp((int)Weight, 100, 900);
            return (ImpellerFontWeight)((w - 100) / 100);
        }
    }

    /// <summary>映射到 Impeller 的样式（Normal/Italic）。</summary>
    public ImpellerFontStyle ImpellerStyle
        => Style == FontStyle.Italic
            ? ImpellerFontStyle.kImpellerFontStyleItalic
            : ImpellerFontStyle.kImpellerFontStyleNormal;

    public void Dispose()
    {
        // 字体注册进程级钉死（见 ImpellerTypographyContextCache）；无逐实例资源。
    }

    private static int NumericWeight(FontWeight weight) => Math.Clamp((int)weight, 1, 999);

    // 家族名里可能出现的字符对别名无约束（不是文件名），但去掉控制字符、
    // 折叠空白，避免同家族因别名净化差异注册出两个别名。'#' 与 ';' 是别名的
    // 结构分隔符，家族名里出现时替换为 '_'（否则 "A#700;Bold" 这类家族名会
    // 与 weight/style 段混淆）。
    private static string Sanitize(string? familyName)
    {
        var chars = (familyName ?? string.Empty).ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i]) || chars[i] is '#' or ';')
                chars[i] = '_';
        }

        return new string(chars).Trim();
    }
}
