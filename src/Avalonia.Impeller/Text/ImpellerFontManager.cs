using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Platform;

namespace Avalonia.Impeller.Text;

/// <summary>
///     Impeller 后端的 <see cref="IFontManagerImpl"/>：用目录扫描 + 最小 sfnt 'name'
///     解析建立家族索引（Avalonia.Skia 依赖 Skia 原生字体管理器拿系统字体；Impeller
///     C SDK 没有系统字体枚举能力——TypographyContext 只认显式 RegisterFont 的字体，
///     所以这里自己扫各平台的标准字体目录）。
///     匹配策略（R4 起对齐 Skia 语义）：家族名精确（忽略大小写）匹配，家族内按
///     OS/2 usWeightClass 选最接近的权重、斜体优先精确；权重/斜体缺失时按 Skia
///     同款规则记录 <see cref="FontSimulations"/>（合成粗体/斜体——记录诚实，
///     Impeller 段落栈无法按 C API 施加合成变形，见 ImpellerTextShaperTypeface 注释）；
///     <see cref="TryMatchCharacter"/> 做**逐字体 cmap 覆盖回退扫描**
///     （Skia 走 SKFontManager.MatchCharacter 的等价物：流式只读各字体 cmap 表 +
///     LRU 缓存 + 每码位决策缓存，避免重复扫目录）。
///     TTC 集合只取第一个 face（读取器限制，注释于此）。
/// </summary>
public sealed class ImpellerFontManager : IFontManagerImpl
{
    private readonly object _gate = new();
    private Dictionary<string, List<FontRecord>>? _index;
    private string? _defaultFamily;

    // R4：码位回退的决策缓存（codepoint → 命中的 face）与已解析 cmap 的 LRU。
    // 决策缓存满即整体清空（简单、有界；CJK 文本的码位高度重复，命中率极高）。
    private readonly Dictionary<int, FontRecord> _fallbackDecisions = new();
    private readonly LinkedList<(string Path, ImpellerFontTableReader.CmapCoverage? Coverage)> _cmapLru = new();
    private readonly Dictionary<string, LinkedListNode<(string, ImpellerFontTableReader.CmapCoverage?)>> _cmapIndex = new(StringComparer.OrdinalIgnoreCase);

    // R4：已构造 typeface 的小容量缓存（同一路径+同模拟参数返回同一实例——
    // TypographyContext 别名幂等与 GlyphTypeface 缓存都受益；溢出清空，
    // 上限按“每实例持有整份字体字节”的现实约束保守取值）。
    private readonly Dictionary<(string Path, FontSimulations Sims), ImpellerPlatformTypeface> _typefaceCache = new();
    private const int MaxCachedTypefaces = 24;
    private const int MaxCachedCmaps = 96;
    private const int MaxFallbackDecisions = 2048;

    private readonly record struct FontRecord(string Path, string Family, FontStyle Style, FontWeight Weight, FontStretch Stretch);

    /// <summary>惰性建立家族索引（首次任何查询触发）。</summary>
    private Dictionary<string, List<FontRecord>> Index
    {
        get
        {
            lock (_gate)
            {
                return _index ??= BuildIndex();
            }
        }
    }

    private static IEnumerable<string> FontDirectories()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(windir))
                windir = Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows";
            yield return Path.Combine(windir, "Fonts");
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Fonts");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            yield return "/System/Library/Fonts";
            yield return "/Library/Fonts";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Fonts");
        }
        else if (OperatingSystem.IsAndroid())
        {
            // 2026-12-20 真机实证：Android 的系统字体在 /system/fonts（Roboto、
            // NotoSansCJK 等）。此前这里只扫 Linux 路径（Android 进程里
            // /usr/share/fonts 不存在），字体索引为空 → TextBlock 排版无字体、
            // 整个 UI 只剩纯色背景（黑屏的假象）。
            yield return "/system/fonts";
            yield return "/product/fonts";
            yield return "/vendor/fonts";
        }
        else
        {
            // Linux/BSD 常见字体根（含 flatpak/snap 之外的常规安装位）。
            yield return "/usr/share/fonts";
            yield return "/usr/local/share/fonts";
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".fonts");
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "fonts");
        }
    }

    private Dictionary<string, List<FontRecord>> BuildIndex()
    {
        var index = new Dictionary<string, List<FontRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in FontDirectories())
        {
            string[] files;
            try
            {
                if (!Directory.Exists(dir))
                    continue;
                files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
                    .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)
                               || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)
                               || f.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
            catch (Exception)
            {
                continue; // 无权限/目录消失——诚实跳过该目录。
            }

            foreach (var file in files)
            {
                try
                {
                    var data = File.ReadAllBytes(file);
                    if (!ImpellerFontTableReader.TryReadFamilyName(data, out var family))
                        continue;
                    if (!ImpellerFontTableReader.TryReadStyle(data, out var weightClass, out var italic))
                        continue;

                    var style = italic ? FontStyle.Italic : FontStyle.Normal;
                    var weight = WeightFromClass(weightClass);
                    var record = new FontRecord(file, family, style, weight, FontStretch.Normal);
                    if (!index.TryGetValue(family, out var list))
                        index[family] = list = new List<FontRecord>();
                    list.Add(record);
                }
                catch (Exception)
                {
                    // 单个文件损坏不拖垮整个索引。
                }
            }
        }

        return index;
    }

    internal static FontWeight WeightFromClass(ushort weightClass)
    {
        // OS/2 usWeightClass 是 100..900 的百分刻度；Avalonia FontWeight 同刻度（枚举值即数值）。
        var clamped = (ushort)Math.Clamp((int)weightClass, 100, 900);
        return (FontWeight)(Math.Round(clamped / 100.0) * 100);
    }

    /// <summary>默认家族按“机器上实际存在”的优先级挑（跨平台测试稳定走方向断言即可）。</summary>
    public string GetDefaultFontFamilyName()
    {
        lock (_gate)
        {
            if (_defaultFamily is not null)
                return _defaultFamily;
        }

        string picked;
        var candidates = new[]
        {
            "Segoe UI", "San Francisco", "Helvetica Neue", "SF Pro Text", "DejaVu Sans",
            "Liberation Sans", "Noto Sans", "Arial", "Ubuntu", "Cantarell"
        };
        var index = Index;
        picked = candidates.FirstOrDefault(c => index.ContainsKey(c))
                 // 没有任何常见家族：取字典序第一个（确定性）。
                 ?? (index.Count > 0 ? index.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).First() : string.Empty);

        lock (_gate)
        {
            _defaultFamily = picked;
        }

        return picked;
    }

    public string[] GetInstalledFontFamilyNames(bool checkForUpdates)
    {
        var names = Index.Keys.ToList();
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names.ToArray();
    }

    public bool TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations, out IPlatformTypeface? platformTypeface)
    {
        platformTypeface = null!;
        if (stream is null)
            return false;

        byte[] data;
        try
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            data = ms.ToArray();
        }
        catch (Exception)
        {
            return false;
        }

        if (!ImpellerFontTableReader.TryReadFamilyName(data, out var family))
            return false;
        _ = ImpellerFontTableReader.TryReadStyle(data, out var weightClass, out var italic);

        platformTypeface = new ImpellerPlatformTypeface(
            data, family,
            italic ? FontStyle.Italic : FontStyle.Normal,
            WeightFromClass(weightClass),
            FontStretch.Normal,
            fontSimulations);
        return true;
    }

    public bool TryCreateGlyphTypeface(
        string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
        out IPlatformTypeface? platformTypeface)
    {
        platformTypeface = null!;
        if (string.IsNullOrEmpty(familyName))
            return false;

        var index = Index;
        if (!index.TryGetValue(familyName, out var records) || records.Count == 0)
            return false;

        var ordered = records
            .OrderBy(r => r.Style != style)                       // 样式精确优先
            .ThenBy(r => Math.Abs((int)r.Weight - (int)weight))   // 权重就近
            .ThenBy(r => r.Path, StringComparer.Ordinal)          // 稳定平手裁决
            .ToArray();

        foreach (var record in ordered)
        {
            // Skia 语义（FontManagerImpl 反编译核对）：请求粗体而命中的 face 不是
            // 粗体 → Bold 模拟位；请求斜体而 face 非斜体 → Italic 模拟位。
            // Impeller 段落栈无法施加合成变形——这里如实记录参数，供
            // GlyphTypeface/诊断读取（已知边界，README 文本节有表）。
            var sims = FontSimulations.None;
            if ((int)weight >= 600 && (int)record.Weight < 600)
                sims |= FontSimulations.Bold;
            if (style == FontStyle.Italic && record.Style != FontStyle.Italic)
                sims |= FontSimulations.Oblique;

            if (TryCreateCached(record, sims, out platformTypeface))
                return true;
            // 该文件读不了（被锁/消失）：按序重试下一个 face——索引是启动时快照。
        }

        return false;
    }

    private bool TryCreateCached(FontRecord record, FontSimulations sims, out IPlatformTypeface? platformTypeface)
    {
        platformTypeface = null!;
        lock (_gate)
        {
            if (_typefaceCache.TryGetValue((record.Path, sims), out var cached))
            {
                platformTypeface = cached;
                return true;
            }
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(record.Path);
        }
        catch (Exception)
        {
            return false;
        }

        var created = new ImpellerPlatformTypeface(
            data, record.Family, record.Style, record.Weight, record.Stretch, sims);
        lock (_gate)
        {
            if (_typefaceCache.Count >= MaxCachedTypefaces)
                _typefaceCache.Clear();
            _typefaceCache[(record.Path, sims)] = created;
        }

        platformTypeface = created;
        return true;
    }

    public bool TryGetFamilyTypefaces(string familyName, out IReadOnlyList<Typeface>? familyTypefaces)
    {
        familyTypefaces = Array.Empty<Typeface>();
        if (string.IsNullOrEmpty(familyName) || !Index.TryGetValue(familyName, out var records))
            return false;

        familyTypefaces = records
            .Select(r => new Typeface(r.Family, r.Style, r.Weight, r.Stretch))
            .ToArray();
        return true;
    }

    /// <summary>
    ///     逐字符回退匹配（R4 起对齐 Skia 的 <c>SKFontManager.MatchCharacter</c> 语义）：
    ///     ① 请求家族命中且其 cmap **覆盖**该码位 → 用它；
    ///     ② 覆盖决策缓存命中 → 用它；
    ///     ③ 按家族字典序扫全部已索引 face 的 cmap（流式只读 cmap 表，LRU 缓存
    ///     解析结果），第一个覆盖的家族内按样式/权重就近取 face → 缓存决策；
    ///     ④ 没有任何字体覆盖（或索引为空）→ 退回默认家族/任意家族
    ///     （Impeller 段落栈自行决定替代字形——与旧行为一致的诚实兜底）。
    /// </summary>
    public bool TryMatchCharacter(
        int codepoint, FontStyle fontStyle, FontWeight fontWeight, FontStretch fontStretch,
        string? familyName, CultureInfo? culture, out IPlatformTypeface? platformTypeface)
    {
        // ① 请求家族优先，但仅当它真的覆盖该码位（Skia 同款：MatchCharacter 不含
        //    该字符时不会返回请求的家族）。
        if (!string.IsNullOrEmpty(familyName)
            && TryCreateGlyphTypeface(familyName!, fontStyle, fontWeight, fontStretch, out platformTypeface)
            && TypefaceCovers(platformTypeface, codepoint))
            return true;

        // ②③ cmap 覆盖扫描（含决策缓存）。
        if (TryMatchByCoverage(codepoint, fontStyle, fontWeight, fontStretch, out var covered))
        {
            platformTypeface = covered;
            return true;
        }

        var fallbackFamily = GetDefaultFontFamilyName();
        if (!string.IsNullOrEmpty(fallbackFamily)
            && TryCreateGlyphTypeface(fallbackFamily, fontStyle, fontWeight, fontStretch, out platformTypeface))
            return true;

        // 连默认家族都没有（目录全空）：字典序第一个家族硬兜底。
        var anyFamily = Index.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (!string.IsNullOrEmpty(anyFamily)
            && TryCreateGlyphTypeface(anyFamily, fontStyle, fontWeight, fontStretch, out var lastResort))
        {
            platformTypeface = lastResort;
            return true;
        }

        platformTypeface = null!;
        return false;
    }

    private static bool TypefaceCovers(IPlatformTypeface typeface, int codepoint)
        => typeface is ImpellerPlatformTypeface impeller
            && impeller.CoversCodepoint(codepoint);

    /// <summary>按 cmap 覆盖扫描（步骤②③；全部在 _gate 内做，LRU/决策缓存同锁）。</summary>
    private bool TryMatchByCoverage(
        int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
        out IPlatformTypeface? platformTypeface)
    {
        platformTypeface = null!;
        lock (_gate)
        {
            if (_fallbackDecisions.TryGetValue(codepoint, out var hit))
                return TryCreateCached(hit, SimsFor(hit, style, weight), out platformTypeface);
        }

        foreach (var family in Index.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (!Index.TryGetValue(family, out var records) || records.Count == 0)
                continue;

            var ordered = records
                .OrderBy(r => r.Style != style)
                .ThenBy(r => Math.Abs((int)r.Weight - (int)weight))
                .ThenBy(r => r.Path, StringComparer.Ordinal);

            foreach (var record in ordered)
            {
                if (!RecordCovers(record, codepoint))
                    continue;

                lock (_gate)
                {
                    if (_fallbackDecisions.Count >= MaxFallbackDecisions)
                        _fallbackDecisions.Clear();
                    _fallbackDecisions[codepoint] = record;
                }

                return TryCreateCached(record, SimsFor(record, style, weight), out platformTypeface);
            }
        }

        return false;
    }

    private static FontSimulations SimsFor(FontRecord record, FontStyle style, FontWeight weight)
    {
        var sims = FontSimulations.None;
        if ((int)weight >= 600 && (int)record.Weight < 600)
            sims |= FontSimulations.Bold;
        if (style == FontStyle.Italic && record.Style != FontStyle.Italic)
            sims |= FontSimulations.Oblique;
        return sims;
    }

    /// <summary>该 face 的 cmap 是否覆盖码位（null 容错：解析失败按不覆盖）。</summary>
    private bool RecordCovers(FontRecord record, int codepoint)
    {
        ImpellerFontTableReader.CmapCoverage? coverage;
        lock (_gate)
        {
            if (_cmapIndex.TryGetValue(record.Path, out var cached))
            {
                _cmapLru.Remove(cached);
                _cmapLru.AddFirst(cached);
                coverage = cached.Value.Item2;
            }
            else
            {
                coverage = LoadCoverage(record.Path);
                var fresh = _cmapLru.AddFirst((record.Path, coverage));
                _cmapIndex[record.Path] = fresh;
                while (_cmapLru.Count > MaxCachedCmaps)
                {
                    var evict = _cmapLru.Last!.Value;
                    _cmapLru.RemoveLast();
                    _cmapIndex.Remove(evict.Item1);
                }
            }
        }

        return coverage?.Covers(codepoint) ?? false;
    }

    private static ImpellerFontTableReader.CmapCoverage? LoadCoverage(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return ImpellerFontTableReader.TryReadCmapCoverage(stream, out var coverage) ? coverage : null;
        }
        catch (Exception)
        {
            return null; // 文件被锁/消失：按不覆盖处理，扫描继续。
        }
    }

    /// <summary>测试与引导用：给一个确实存在的默认字体文件路径（找不到返回 null）。</summary>
    internal static string? DefaultFontFilePath()
    {
        var mgr = Shared;
        var family = mgr.GetDefaultFontFamilyName();
        if (string.IsNullOrEmpty(family) || !mgr.Index.TryGetValue(family, out var records) || records.Count == 0)
            return null;
        return records.OrderBy(r => r.Style != FontStyle.Normal)
            .ThenBy(r => Math.Abs((int)r.Weight - 400))
            .ThenBy(r => r.Path, StringComparer.Ordinal)
            .First().Path;
    }

    /// <summary>进程共享实例（测试与 I4 装配用）。</summary>
    public static ImpellerFontManager Shared { get; } = new();
}
