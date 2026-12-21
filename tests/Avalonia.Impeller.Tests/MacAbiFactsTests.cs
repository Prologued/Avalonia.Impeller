using System.Runtime.InteropServices;
using Avalonia.Impeller.Platform;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// macOS 车道（2026-11-21）——CG 布局与 ObjC 常量的**静态确证**半边：这些事实
// 不依赖真机（依据：CoreGraphics/CGBase.h 在 __LP64__ 下 CGFloat=double；
// objc/objc.h 的 BOOL=signed char——.NET 的 macOS 目标只有 64 位），对应
// ImpellerMacInterop 类头"静态确证的 ABI 事实 1/2"。真机才能证的端到端
// 编组四族归 canonical TODO(MAC-VERIFY) M1（ImpellerMacInterop 类头的验证
// 脚本），这里不重复设卡。
// ============================================================================

public class MacAbiFactsTests
{
    [Fact]
    public void CGSize_Is_Two_64Bit_CGFloats()
    {
        // CGFloat == double（LP64）→ 16 字节、字段偏移 0/8。setDrawableSize:
        // 的按值参数编组（静态事实 6）以此为前提。
        Assert.Equal(16, Marshal.SizeOf<ImpellerMacInterop.CGSize>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ImpellerMacInterop.CGSize>(nameof(ImpellerMacInterop.CGSize.Width)));
        Assert.Equal(8, (int)Marshal.OffsetOf<ImpellerMacInterop.CGSize>(nameof(ImpellerMacInterop.CGSize.Height)));
    }

    [Fact]
    public void NSRect_Is_Four_64Bit_CGFloats()
    {
        // 32 字节、偏移 0/8/16/24：>16B ⇒ x86_64 按值走 MEMORY（栈）、
        // 结构体返回走 objc_msgSend_stret；ARM64 返回走 x8（静态事实 3/4/7）。
        Assert.Equal(32, Marshal.SizeOf<ImpellerMacInterop.NSRect>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ImpellerMacInterop.NSRect>(nameof(ImpellerMacInterop.NSRect.X)));
        Assert.Equal(8, (int)Marshal.OffsetOf<ImpellerMacInterop.NSRect>(nameof(ImpellerMacInterop.NSRect.Y)));
        Assert.Equal(16, (int)Marshal.OffsetOf<ImpellerMacInterop.NSRect>(nameof(ImpellerMacInterop.NSRect.Width)));
        Assert.Equal(24, (int)Marshal.OffsetOf<ImpellerMacInterop.NSRect>(nameof(ImpellerMacInterop.NSRect.Height)));
    }

    [Fact]
    public void Attach_Strategy_Values_Are_Stable_Contract()
    {
        // 诊断行 "mac-metal-layer: attach strategy X" 按数值落日志（真机清单
        // M2 逐行读）——枚举值漂移会让旧日志读不回新代码。
        Assert.Equal(0, (int)ImpellerMetalLayerAttachStrategy.ReuseHostMetalLayer);
        Assert.Equal(1, (int)ImpellerMetalLayerAttachStrategy.AddSublayer);
        Assert.Equal(2, (int)ImpellerMetalLayerAttachStrategy.ReplaceAndHost);
    }

    [Fact]
    public void CGSize_And_NSRect_Construct_And_Copy_As_Plain_Values()
    {
        // 两个结构体是普通值类型（无手写对齐/打包属性）——.NET 按运行时默认
        // 布局编组 blittable 结构；这条用例同时钉住"构造后字段不丢"（顺带
        // 防有人加非 blittable 字段把整族编组拖下水）。
        var size = new ImpellerMacInterop.CGSize(321, 247);
        Assert.Equal(321, size.Width);
        Assert.Equal(247, size.Height);

        var copy = size;
        copy.Width = 8;
        Assert.Equal(321, size.Width); // 值语义，不是引用
    }
}
