using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Avalonia.Impeller;

/// <summary>GPU identity facts as best-effort readable without creating any
/// graphics context (R3 性能-4, 2026-12-01): vendor and device name plus driver
/// version, with the reader they came from. Windows is the rich source
/// (display-class registry: marketing names + driver versions); Linux gives
/// PCI ids and the kernel driver name (+ version only for NVIDIA's procfs) —
/// matching on Linux therefore leans on vendor/driver fields. Identity is
/// deliberately coarse: it feeds a conservative blacklist, not a system
/// information page.</summary>
public sealed record ImpellerGpuFacts(string Vendor, string Device, string Driver, string Source)
{
    public override string ToString() => $"{Vendor} | {Device} | {Driver} ({Source})";
}

/// <summary>One blacklist row. Two shapes share this class:
/// <list type="bullet">
/// <item>field-shaped (the built-in table): separate vendor/device/driver
/// regexes, AND across the provided fields, empty pattern = wildcard;</item>
/// <item>combined-shaped (user tokens via
/// <see cref="ImpellerGpuBlacklist.ConfigVariable"/>): one regex against the
/// whole <c>"vendor | device | driver"</c> line — one environment variable
/// must stay writable by hand.</item>
/// </list>
/// Regexes compile case-insensitive; an invalid pattern makes the entry
/// never match (and is noted once) — a broken user config must not break
/// startup.</summary>
public sealed class ImpellerGpuBlacklistEntry
{
    /// <summary>Never-matching sentinel: an INVALID pattern must not collapse
    /// into a wildcard (a broken user token that silently matched everything
    /// would blacklist every machine).</summary>
    private static readonly Regex NeverMatch = new(@"(?!x)x");

    private readonly Regex? _vendor;
    private readonly Regex? _device;
    private readonly Regex? _driver;
    private readonly Regex? _combined;
    private readonly bool _isCombined;

    /// <summary>Field-shaped row (built-in table).</summary>
    public ImpellerGpuBlacklistEntry(string vendorPattern, string devicePattern, string driverPattern, string reason)
    {
        Reason = reason;
        _vendor = CompileOrNull(vendorPattern);
        _device = CompileOrNull(devicePattern);
        _driver = CompileOrNull(driverPattern);
    }

    /// <summary>Combined-shaped row (user config token): the pattern matches
    /// against the whole facts line.</summary>
    public static ImpellerGpuBlacklistEntry ForCombinedPattern(string pattern, string reason) =>
        new(reason, CompileOrNull(pattern));

    private ImpellerGpuBlacklistEntry(string reason, Regex? combined)
    {
        Reason = reason;
        _isCombined = true;
        _combined = combined;
    }

    public string Reason { get; }

    /// <summary>One-line description for the fallback reason: what this row
    /// is looking for (empty patterns named as wildcards).</summary>
    public string Describe()
    {
        if (_isCombined)
            return $"pattern '{_combined}'";
        return $"vendor={DescribePattern(_vendor)} device={DescribePattern(_device)} driver={DescribePattern(_driver)}";
    }

    private static string DescribePattern(Regex? r) => r is null ? "(any)" : $"'{r}'";

    public bool Matches(ImpellerGpuFacts facts)
    {
        if (_isCombined)
            return _combined is { } combined &&
                   combined.IsMatch($"{facts.Vendor} | {facts.Device} | {facts.Driver}");
        return (_vendor is null || _vendor.IsMatch(facts.Vendor))
            && (_device is null || _device.IsMatch(facts.Device))
            && (_driver is null || _driver.IsMatch(facts.Driver));
    }

    private static Regex? CompileOrNull(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null; // 空模式 = 该字段通配
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            // 坏正则（多半来自用户 env）：这一条永不匹配（不是通配），
            // 记一笔诊断而不是炸启动。
            ImpellerBackendDiagnostics.Note("gpu-blacklist",
                $"invalid pattern '{pattern}' — entry ignored");
            return NeverMatch;
        }
    }
}

/// <summary>Known-bad GPU driver gate for the Impeller ladder (R3 性能-4,
/// 2026-12-01): when the machine's graphics driver matches a blacklisted
/// family, the selector drops to Skia BEFORE any deep probe runs. A deep
/// probe passing on such a driver only delays the crash to the first real
/// window — the probe's minimal context often avoids the pathological path
/// that production presentation hits. The discipline is deliberately
/// conservative:
/// <list type="bullet">
/// <item>identity readable and matched → Skia with the matched row and reason
/// recorded;</item>
/// <item>a reader exists on this platform but identity came back EMPTY → Skia
/// as well (an unknown driver cannot be proven safe — fail to the usable path
/// rather than gamble on a crash);</item>
/// <item>no reader implemented for this platform (macOS/Android/Browser) →
/// skip entirely — those platforms are already gated by the platform matrix
/// and the first window's honest fallback, and a blanket downgrade would
/// disable supported lanes;</item>
/// <item>the check runs on every impeller request, BEFORE the probe cache is
/// consulted — a driver updated into a blacklisted version is caught even
/// when yesterday's probe passed.</item>
/// </list>
/// The built-in table is a starting set of known-problem shapes to be refined
/// from field reports; users override it wholesale with
/// <c>DASHSTUDIO_GPU_BLACKLIST</c>: unset → built-in table;
/// <c>off</c>/<c>none</c>/<c>0</c> → blacklist disabled entirely;
/// otherwise a ';'-separated list of regex tokens, each matched (case
/// -insensitive) against the combined <c>vendor | device | driver</c> line of
/// any adapter.</summary>
public static class ImpellerGpuBlacklist
{
    /// <summary>User override variable: see the class doc for the value grammar.</summary>
    public const string ConfigVariable = "DASHSTUDIO_GPU_BLACKLIST";

    /// <summary>Test seam: wholesale facts override (a real read needs a real
    /// OS — CI pins the table behaviour with fake adapters instead). Returning
    /// an empty adapter list WITH HasReader=true models "reader exists, saw
    /// nothing"; HasReader=false models "no reader for this platform".</summary>
    internal static Func<(IReadOnlyList<ImpellerGpuFacts> Adapters, bool HasReader)>? CollectorOverrideForTests;

    /// <summary>The built-in starting table (initial heuristic shapes —
    /// refine from field reports, do not grow it speculatively).</summary>
    public static IReadOnlyList<ImpellerGpuBlacklistEntry> DefaultTable { get; } =
    [
        // Sandy/Ivy Bridge iGPU: GLES3 incomplete through ANGLE, the classic
        // crash/hang family for Impeller-style pipelines.
        new("Intel", @"HD Graphics\s*(2000|2500|3000|4000)\b", "",
            "Gen6/Gen7 Intel iGPU (Sandy/Ivy Bridge): incomplete GLES3 via ANGLE — known crash/hang family"),
        // Pre-2020 NVIDIA drivers: missing Vulkan/GL features the Impeller
        // backends require (device-lost hangs reported on this family).
        new("NVIDIA", "", @"^([0-3][0-9]{2}|4[0-4][0-9])(\.\d+)+",
            "NVIDIA driver older than 456.xx: missing Vulkan/GL features Impeller requires — device-lost hang family"),
        // TeraScale/VLIW Radeon: no functioning Vulkan ICD, legacy GL drivers
        // crash on present.
        new("AMD|ATI", @"Radeon\s*(HD\s*[2-7]\d{3}|R[5-9] [2-9]\d{2})", "",
            "TeraScale/VLIW-era AMD Radeon: no functioning Vulkan ICD, legacy GL drivers crash on present"),
    ];

    private static IReadOnlyList<ImpellerGpuBlacklistEntry>? _cachedTable;
    private static string? _cachedRaw;

    /// <summary>Resolves the effective table from
    /// <see cref="ConfigVariable"/> (cached per raw value). Never throws.</summary>
    public static IReadOnlyList<ImpellerGpuBlacklistEntry> LoadTable()
    {
        var raw = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrEmpty(raw))
            return DefaultTable;
        if (raw.Equals("off", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("none", StringComparison.OrdinalIgnoreCase)
            || raw == "0")
            return [];
        if (_cachedTable is { } cached && _cachedRaw == raw)
            return cached;
        var entries = new List<ImpellerGpuBlacklistEntry>();
        foreach (var token in raw.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            entries.Add(ImpellerGpuBlacklistEntry.ForCombinedPattern(
                token, $"user blacklist ({ConfigVariable})"));
        _cachedTable = entries;
        _cachedRaw = raw;
        return entries;
    }

    /// <summary>True when this machine must not enter the Impeller ladder;
    /// <paramref name="reason"/> then carries the matched row (or the fail
    /// -safe text for unreadable identity). Never throws; every branch is
    /// recorded in <see cref="ImpellerBackendDiagnostics.ProbeLog"/>.</summary>
    public static bool IsBlocked(out string reason)
    {
        reason = "";
        var table = LoadTable();
        var (adapters, hasReader) = CollectFacts();

        if (!hasReader)
        {
            ImpellerBackendDiagnostics.Note("gpu-blacklist",
                "no GPU identity reader for this platform — blacklist skipped (platform matrix + first-window fallback still gate)");
            return false;
        }
        if (table.Count == 0)
        {
            ImpellerBackendDiagnostics.Note("gpu-blacklist", "table disabled — pass");
            return false;
        }
        if (adapters.Count == 0)
        {
            reason = "GPU identity could not be read although this platform has a reader — " +
                     "an unknown driver cannot be proven safe, failing safe to Skia " +
                     $"({ConfigVariable}=off disables this gate)";
            ImpellerBackendDiagnostics.Note("gpu-blacklist", "identity unavailable → fail-safe fallback");
            return true;
        }

        foreach (var adapter in adapters)
        {
            foreach (var entry in table)
            {
                if (!entry.Matches(adapter))
                    continue;
                reason = $"blacklisted GPU driver: {entry.Describe()} matched " +
                         $"'{adapter}' — {entry.Reason}";
                ImpellerBackendDiagnostics.Note("gpu-blacklist", $"MATCH — {reason}");
                return true;
            }
        }
        var summary = string.Join("; ", adapters.Select(a => a.ToString()));
        ImpellerBackendDiagnostics.Note("gpu-blacklist",
            $"no match ({table.Count} entries) — {summary}");
        return false;
    }

    private static (IReadOnlyList<ImpellerGpuFacts> Adapters, bool HasReader) CollectFacts() =>
        CollectorOverrideForTests is { } collector
            ? collector()
            : CollectPlatformFacts();

    private static (IReadOnlyList<ImpellerGpuFacts>, bool) CollectPlatformFacts()
    {
        if (OperatingSystem.IsWindows())
            return (ReadWindowsDisplayClassAdapters(), true);
        if (OperatingSystem.IsLinux())
            return (ReadLinuxDrmAdapters(), true);
        return (Array.Empty<ImpellerGpuFacts>(), false);
    }

    /// <summary>Windows: the display device class registry
    /// (<c>HKLM\SYSTEM\...\Class\{'{4d36e968-e325-11ce-bfc1-08002be10318}'}\00XX</c>)
    /// lists every display adapter with DriverDesc (marketing name),
    /// ProviderName (vendor) and DriverVersion — no WMI, no packages, no
    /// graphics context. Any read failure lands as an empty list, which
    /// <see cref="IsBlocked"/> turns into the fail-safe fallback.</summary>
    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<ImpellerGpuFacts> ReadWindowsDisplayClassAdapters()
    {
        const string displayClassKey =
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        var found = new List<ImpellerGpuFacts>();
        try
        {
            using var classRoot = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(displayClassKey);
            if (classRoot is null)
                return found;
            foreach (var sub in classRoot.GetSubKeyNames())
            {
                // 显示类下的适配器子键固定是 0000..00NN 四位编号；其余子键
                // （Properties 等）没有 DriverDesc，跳过。
                if (sub.Length != 4 || !sub.StartsWith("00", StringComparison.Ordinal))
                    continue;
                using var key = classRoot.OpenSubKey(sub);
                var device = key?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(device))
                    continue;
                var vendor = key?.GetValue("ProviderName") as string ?? "";
                var driver = key?.GetValue("DriverVersion") as string ?? "";
                found.Add(new ImpellerGpuFacts(vendor, device, driver, $"win-registry\\{sub}"));
            }
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("gpu-blacklist",
                $"registry read failed ({ex.GetType().Name}) — treating as no identity");
        }
        return found;
    }

    /// <summary>Linux: DRM sysfs — one row per <c>/sys/class/drm/card*</c>
    /// with a PCI vendor/device id and the kernel driver name from uevent
    /// (plus the userspace version from procfs for NVIDIA). Coarse but honest:
    /// the matching leans on vendor + driver fields here.</summary>
    private static IReadOnlyList<ImpellerGpuFacts> ReadLinuxDrmAdapters()
    {
        var found = new List<ImpellerGpuFacts>();
        try
        {
            const string root = "/sys/class/drm";
            if (!Directory.Exists(root))
                return found;
            foreach (var dir in Directory.EnumerateDirectories(root, "card*"))
            {
                var deviceDir = Path.Combine(dir, "device");
                var vendorId = TryRead(Path.Combine(deviceDir, "vendor"))?.Trim();
                if (string.IsNullOrWhiteSpace(vendorId))
                    continue;
                var deviceId = TryRead(Path.Combine(deviceDir, "device"))?.Trim() ?? "";
                var driverName = "";
                if (TryRead(Path.Combine(deviceDir, "uevent")) is { } uevent)
                {
                    driverName = uevent.Split('\n')
                        .FirstOrDefault(l => l.StartsWith("DRIVER=", StringComparison.Ordinal))?
                        ["DRIVER=".Length..].Trim() ?? "";
                }
                var driver = driverName.Equals("nvidia", StringComparison.OrdinalIgnoreCase)
                    ? $"{driverName} {TryReadNvidiaDriverVersion()}".TrimEnd()
                    : driverName;
                found.Add(new ImpellerGpuFacts(
                    VendorNameFor(vendorId), $"{vendorId}:{deviceId}", driver,
                    $"linux-sysfs:{Path.GetFileName(dir)}"));
            }
        }
        catch (Exception ex)
        {
            ImpellerBackendDiagnostics.Note("gpu-blacklist",
                $"sysfs read failed ({ex.GetType().Name}) — treating as no identity");
        }
        return found;
    }

    private static string TryRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return "";
        }
    }

    private static string VendorNameFor(string pciVendorId)
    {
        var id = pciVendorId.Trim().ToLowerInvariant();
        return id switch
        {
            "0x8086" => "Intel",
            "0x10de" => "NVIDIA",
            "0x1002" or "0x1022" => "AMD",
            "0x15ad" => "VMware",
            "0x1af4" => "virtio",
            "0x1234" => "QEMU",
            _ => pciVendorId,
        };
    }

    /// <summary>First <c>NNN.NN(.NN)</c> token in
    /// <c>/proc/driver/nvidia/version</c> ("NVRM version: ... 550.54.14 ...").</summary>
    private static string TryReadNvidiaDriverVersion()
    {
        var text = TryRead("/proc/driver/nvidia/version");
        if (string.IsNullOrEmpty(text))
            return "";
        var match = Regex.Match(text, @"\b\d{3}\.\d{2}(?:\.\d+)?\b");
        return match.Success ? match.Value : "";
    }
}
