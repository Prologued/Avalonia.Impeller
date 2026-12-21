using System.Reflection;
using Avalonia.Impeller;
using Avalonia.Impeller.Platform;
using Avalonia.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// R5 车道（API 契约）——2026-11-18。
//
// 这组测试存在的理由是**上游漂移**：Avalonia 12.x 每加一个渲染契约成员，下游
// 后端如果没跟上，表现不是编译错误（用户只消费这个包，不实现接口）而是"某个
// 绘制路径安静地退化"。所以把接口的**成员清单**（名字 + 参数类型）逐条钉住：
// Avalonia 升级后这里第一个红，且直接告出新增/删除的成员名。
//
// 两个判据：
//   1. 接口成员清单 == 钉住的清单（漂移即红）。
//   2. 每个接口成员在我们的实现类型上都有**公开**对应成员（显式接口实现会
//      被点名——显式实现意味着成员没进公共面，扩展点等于不存在）。
//
// 例外：默认接口实现（DIM）允许不覆写，但必须确实是 DIM（有方法体），
// 例如 IPlatformRenderInterfaceContext.IsReadyToCreateRenderTarget。
// ============================================================================

public class R5ApiContractTests
{
    private static string Describe(MethodInfo m) =>
        $"{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})";

    private static string[] Snapshot(Type type) => type
        .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Select(Describe)
        .OrderBy(s => s, StringComparer.Ordinal)
        .ToArray();

    private static void AssertImplementedPublicly(Type interfaceType, Type implementer)
    {
        Assert.True(interfaceType.IsAssignableFrom(implementer),
            $"{implementer.Name} 没有实现 {interfaceType.Name}");

        var missing = new List<string>();
        var explicitImpls = new List<string>();
        foreach (var member in interfaceType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            var parameters = member.GetParameters().Select(p => p.ParameterType).ToArray();
            var method = implementer.GetMethod(
                member.Name,
                BindingFlags.Public | BindingFlags.Instance,
                null,
                parameters,
                null);

            if (method is null)
            {
                // 允许默认接口实现（DIM）不覆写——但必须真的有实现体，否则这是缺口。
                if (member.GetMethodBody() is not null)
                    missing.Add(Describe(member));
                continue;
            }

            // 显式接口实现的名字带声明接口前缀（"IFoo.Bar"），公共实现不会。
            if (method.Name.Contains('.') || method.IsPrivate)
                explicitImpls.Add(Describe(member));
        }

        Assert.True(missing.Count == 0,
            $"{implementer.Name} 缺少（或只有 DIM 而接口成员无实现体）这些成员:{Environment.NewLine}  " +
            string.Join($"{Environment.NewLine}  ", missing));
        Assert.True(explicitImpls.Count == 0,
            $"{implementer.Name} 把这些接口成员写成了显式实现（不在公共面上）:{Environment.NewLine}  " +
            string.Join($"{Environment.NewLine}  ", explicitImpls));
    }

    // ---- 1. 清单钉死 -------------------------------------------------------

    [Fact]
    public void IPlatformRenderInterface_MembersMatchThePinnedSnapshot()
    {
        var expected = new[]
        {
            "BuildGlyphRunGeometry(GlyphRun)",
            "CreateBackendContext(IPlatformGraphicsContext)",
            "CreateCombinedGeometry(GeometryCombineMode, IGeometryImpl, IGeometryImpl)",
            "CreateEllipseGeometry(Rect)",
            "CreateGeometryGroup(FillRule, IReadOnlyList`1)",
            "CreateGlyphRun(GlyphTypeface, Double, IReadOnlyList`1, Point)",
            "CreateLineGeometry(Point, Point)",
            "CreateRectangleGeometry(Rect)",
            "CreateRegion()",
            "CreateRenderTargetBitmap(PixelSize, Vector)",
            "CreateStreamGeometryBuilder(IGeometryImpl)",
            "CreateWriteableBitmap(PixelSize, Vector, PixelFormat, AlphaFormat)",
            "IsSupportedBitmapPixelFormat(PixelFormat)",
            "LoadBitmap(PixelFormat, AlphaFormat, IntPtr, PixelSize, Vector, Int32)",
            "LoadBitmap(Stream)",
            "LoadBitmap(String)",
            "LoadBitmapToHeight(Stream, Int32, BitmapInterpolationMode)",
            "LoadBitmapToWidth(Stream, Int32, BitmapInterpolationMode)",
            "LoadWriteableBitmap(Stream)",
            "LoadWriteableBitmap(String)",
            "LoadWriteableBitmapToHeight(Stream, Int32, BitmapInterpolationMode)",
            "LoadWriteableBitmapToWidth(Stream, Int32, BitmapInterpolationMode)",
            "ResizeBitmap(IBitmapImpl, PixelSize, BitmapInterpolationMode)",
            "get_DefaultAlphaFormat()",
            "get_DefaultPixelFormat()",
            "get_SupportsIndividualRoundRects()",
            "get_SupportsRegions()",
        }.OrderBy(s => s, StringComparer.Ordinal).ToArray();

        Assert.Equal(expected, Snapshot(typeof(IPlatformRenderInterface)));
    }

    [Fact]
    public void IDrawingContextImpl_MembersMatchThePinnedSnapshot()
    {
        var expected = new[]
        {
            "Clear(Color)",
            "CreateLayer(PixelSize)",
            "DrawBitmap(IBitmapImpl, Double, Rect, Rect)",
            "DrawBitmap(IBitmapImpl, IBrush, Rect, Rect)",
            "DrawEllipse(IBrush, IPen, Rect)",
            "DrawGeometry(IBrush, IPen, IGeometryImpl)",
            "DrawGlyphRun(IBrush, IGlyphRunImpl)",
            "DrawLine(IPen, Point, Point)",
            "DrawRectangle(IBrush, IPen, RoundedRect, BoxShadows)",
            "DrawRegion(IBrush, IPen, IPlatformRenderInterfaceRegion)",
            "GetFeature(Type)",
            "PopClip()",
            "PopGeometryClip()",
            "PopLayer()",
            "PopOpacity()",
            "PopOpacityMask()",
            "PopRenderOptions()",
            "PopTextOptions()",
            "PushClip(IPlatformRenderInterfaceRegion)",
            "PushClip(Rect)",
            "PushClip(RoundedRect)",
            "PushGeometryClip(IGeometryImpl)",
            "PushLayer(Rect)",
            "PushOpacity(Double, Nullable`1)",
            "PushOpacityMask(IBrush, Rect)",
            "PushRenderOptions(RenderOptions)",
            "PushTextOptions(TextOptions)",
            "get_Transform()",
            "set_Transform(Matrix)",
        }.OrderBy(s => s, StringComparer.Ordinal).ToArray();

        Assert.Equal(expected, Snapshot(typeof(IDrawingContextImpl)));
    }

    [Fact]
    public void IPlatformRenderInterfaceContext_MembersMatchThePinnedSnapshot()
    {
        var expected = new[]
        {
            "CreateOffscreenRenderTarget(PixelSize, Vector, Boolean)",
            "CreateRenderTarget(IEnumerable`1)",
            "IsReadyToCreateRenderTarget(IEnumerable`1)",
            "get_IsLost()",
            "get_MaxOffscreenRenderTargetPixelSize()",
            "get_PublicFeatures()",
        }.OrderBy(s => s, StringComparer.Ordinal).ToArray();

        Assert.Equal(expected, Snapshot(typeof(IPlatformRenderInterfaceContext)));
    }

    // ---- 2. 实现面 ---------------------------------------------------------

    [Fact]
    public void ImpellerRenderInterface_ImplementsEveryMemberPublicly()
        => AssertImplementedPublicly(typeof(IPlatformRenderInterface), typeof(ImpellerRenderInterface));

    [Fact]
    public void ImpellerDrawingContext_ImplementsEveryMemberPublicly()
    {
        AssertImplementedPublicly(typeof(IDrawingContextImpl), typeof(ImpellerDrawingContextImpl));
        AssertImplementedPublicly(typeof(IDrawingContextImplWithEffects), typeof(ImpellerDrawingContextImpl));

        // R1 的修复本体：类必须**声明** IDrawingContextImplWithEffects，否则
        // 生产路径永远走 Avalonia 的 CPU 效果回退（那两百行成了死代码）。
        var supported = typeof(IDrawingContextImplWithEffects)
            .IsAssignableFrom(typeof(ImpellerDrawingContextImpl));
        Assert.True(supported, "ImpellerDrawingContextImpl 必须声明 IDrawingContextImplWithEffects");
    }

    [Fact]
    public void CreateDrawingContext_ReturnsAnEffectsCapableContext()
    {
        using var rt = new ImpellerRenderTargetBitmapImpl(new PixelSize(4, 4), new Vector(96, 96));
        var context = rt.CreateDrawingContext();
        Assert.IsAssignableFrom<IDrawingContextImplWithEffects>(context);
        context.Dispose();
    }

    [Fact]
    public void ImpellerRenderTargetBitmap_ImplementsTheReadableBitmapContract()
    {
        AssertImplementedPublicly(typeof(IRenderTargetBitmapImpl), typeof(ImpellerRenderTargetBitmapImpl));
        AssertImplementedPublicly(typeof(IReadableBitmapImpl), typeof(ImpellerRenderTargetBitmapImpl));
        AssertImplementedPublicly(typeof(IBitmapImpl), typeof(ImpellerRenderTargetBitmapImpl));
    }

    [Fact]
    public void ImpellerOffscreenLayer_ImplementsTheLayerContract()
        => AssertImplementedPublicly(typeof(IDrawingContextLayerImpl), typeof(ImpellerOffscreenLayerImpl));

    [Fact]
    public void BackendContext_IsAnIPlatformRenderInterfaceContext()
    {
        var create = typeof(ImpellerRenderInterface).GetMethod(
            "CreateBackendContext", BindingFlags.Public | BindingFlags.Instance)!;
        var contextType = create.ReturnType;
        Assert.True(typeof(IPlatformRenderInterfaceContext).IsAssignableFrom(contextType),
            $"CreateBackendContext 返回 {contextType}，没有实现 IPlatformRenderInterfaceContext");

        // 同样只要求"公开成员 + 无 DIM 缺口"。
        AssertImplementedPublicly(typeof(IPlatformRenderInterfaceContext), contextType);
    }

    [Fact]
    public void ImpellerWindowRenderTarget_ImplementsIRenderTarget()
    {
        Assert.True(typeof(Avalonia.Platform.IRenderTarget).IsAssignableFrom(
            typeof(ImpellerWindowRenderTarget)));
    }

    [Fact]
    public void ImpellerBitmap_ImplementsTheBitmapContract()
    {
        var bitmapType = typeof(Avalonia.Impeller.Media.ImpellerBitmapImpl);
        AssertImplementedPublicly(typeof(IBitmapImpl), bitmapType);
        AssertImplementedPublicly(typeof(IReadableBitmapImpl), bitmapType);
    }

    [Fact]
    public void ImpellerGlyphRun_ImplementsTheGlyphRunContract()
    {
        Assert.True(typeof(Avalonia.Platform.IGlyphRunImpl).IsAssignableFrom(
            typeof(Avalonia.Impeller.Text.ImpellerGlyphRunImpl)));
    }

    [Fact]
    public void ImpellerGeometry_ImplementsTheGeometryContract()
    {
        Assert.True(typeof(Avalonia.Platform.IGeometryImpl).IsAssignableFrom(
            typeof(ImpellerGeometryImpl)));
        Assert.True(typeof(Avalonia.Platform.IStreamGeometryImpl).IsAssignableFrom(
            typeof(ImpellerStreamGeometryImpl)));
    }

    [Fact]
    public void WriteableBitmap_ImplementsTheWriteableBitmapContract()
    {
        AssertImplementedPublicly(typeof(IWriteableBitmapImpl),
            typeof(Avalonia.Impeller.Media.ImpellerWriteableBitmapImpl));
    }
}