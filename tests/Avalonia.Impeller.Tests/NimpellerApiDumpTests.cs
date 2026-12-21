// I1 车道工具测试：把 NImpeller 3.50.0.1 的托管 API 全量 dump 到文本文件，
// 供实现侧核对签名（PowerShell 5.1 加载不了 net10.0 程序集，只能在测试宿主里反射）。
// 这个测试本身只断言「关心的类型都存在」，dump 文件写在 bin 下，不入 git。
using System;
using System.Linq;
using System.Reflection;
using System.Text;
using Xunit;

namespace Avalonia.Impeller.Tests;

public class NimpellerApiDumpTests
{
    private static readonly string[] s_types =
    {
        "ImpellerContext", "ImpellerSurface", "ImpellerDisplayListBuilder", "ImpellerDisplayList",
        "ImpellerPath", "ImpellerPathBuilder", "ImpellerPaint", "ImpellerColorSource",
        "ImpellerMatrix", "ImpellerRect", "ImpellerPoint", "ImpellerISize", "ImpellerSize",
        "ImpellerColor", "ImpellerRoundingRadii", "ImpellerTexture", "ImpellerTextureDescriptor",
        "ImpellerImageFilter", "ImpellerMaskFilter", "ImpellerColorFilter", "ImpellerColorMatrix",
        "ImpellerBlendMode", "ImpellerDrawStyle", "ImpellerFillType", "ImpellerStrokeCap",
        "ImpellerStrokeJoin", "ImpellerTileMode", "ImpellerPixelFormat", "ImpellerTextureSampling",
        "ImpellerContextVulkanSettings", "ImpellerContextVulkanInfo", "ImpellerVulkanSwapchain",
        "ImpellerParagraph", "ImpellerParagraphBuilder", "ImpellerTypographyContext",
        "ImpellerColorSpace", "ImpellerBlurStyle", "ImpellerClipOperation",
    };

    private static readonly string[] s_avaloniaTypes =
    {
        "Avalonia.Platform.IGeometryContext",
        "Avalonia.Platform.IPlatformRenderInterfaceRegion",
        "Avalonia.Platform.IStreamGeometryContextImpl",
        "Avalonia.Platform.IWriteableBitmapImpl",
        "Avalonia.Platform.IDrawingContextLayerImpl",
        "Avalonia.Platform.IPlatformRenderInterfaceContext",
        "Avalonia.Media.GlyphRun",        "Avalonia.Media.IPen",
        "Avalonia.Media.IDashStyle",
        "Avalonia.Media.ILinearGradientBrush",
        "Avalonia.Media.IRadialGradientBrush",
        "Avalonia.Media.IGradientBrush",
        "Avalonia.Media.IBrush",
        "Avalonia.Media.ITransform",
    };

    [Fact]
    public void Dump_Nimpeller_Managed_Api_Surface()
    {
        var asm = typeof(NImpeller.ImpellerContext).Assembly;
        var sb = new StringBuilder();
        foreach (var name in s_types)
        {
            var t = asm.GetType("NImpeller." + name, throwOnError: false);
            if (t is null)
            {
                sb.AppendLine($"### MISSING NImpeller.{name}");
                continue;
            }

            sb.AppendLine($"=== {name} : {t.BaseType?.FullName} {(t.IsEnum ? "[enum]" : t.IsValueType ? "[struct]" : "[class]")} ===");
            const BindingFlags F = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var c in t.GetConstructors(F))
                sb.AppendLine($"  ctor({string.Join(", ", c.GetParameters().Select(p => $"{p.ParameterType.FullName ?? p.ParameterType.Name} {p.Name}{(p.HasDefaultValue ? $" = {p.DefaultValue ?? "null"}" : "")}"))})");
            foreach (var f in t.GetFields(F))
                sb.AppendLine($"  field {f.FieldType.FullName ?? f.FieldType.Name} {f.Name}{(f.IsStatic ? " [static]" : "")}");
            foreach (var p in t.GetProperties(F))
                sb.AppendLine($"  prop {p.PropertyType.FullName ?? p.PropertyType.Name} {p.Name}");
            foreach (var m in t.GetMethods(F).Where(m => !m.IsSpecialName))
                sb.AppendLine($"  {(m.IsStatic ? "static " : "")}{m.ReturnType.FullName ?? m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{(p.IsOut ? "out " : "")}{p.ParameterType.FullName ?? p.ParameterType.Name} {p.Name}"))})");
        }

        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "nimpeller-members.txt");
        System.IO.File.WriteAllText(path, sb.ToString());

        // Avalonia 12.1.1 契约面（直接反射发行的 Avalonia.Base，逐字面真实）
        var av = typeof(Avalonia.Matrix).Assembly;
        var sb2 = new StringBuilder();
        foreach (var name in s_avaloniaTypes)
        {
            var t = Type.GetType(name + ", Avalonia.Base", throwOnError: false) ?? av.GetType(name, false);
            if (t is null)
            {
                sb2.AppendLine($"### MISSING {name}");
                continue;
            }

            sb2.AppendLine($"=== {name} {(t.IsEnum ? "[enum]" : t.IsValueType ? "[struct]" : t.IsInterface ? "[iface]" : "[class]")} ===");
            const BindingFlags F = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var p in t.GetProperties(F))
                sb2.AppendLine($"  prop {p.PropertyType.Name} {p.Name}");
            foreach (var m in t.GetMethods(F).Where(m => !m.IsSpecialName))
                sb2.AppendLine($"  {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
        }

        System.IO.File.WriteAllText(
            System.IO.Path.Combine(AppContext.BaseDirectory, "avalonia-contracts.txt"), sb2.ToString());

        Assert.True(System.IO.File.Exists(path));
        Assert.DoesNotContain("### MISSING", sb.ToString() + sb2.ToString());
    }
}
