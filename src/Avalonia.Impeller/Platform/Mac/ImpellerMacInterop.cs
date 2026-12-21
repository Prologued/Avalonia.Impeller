using System.Runtime.InteropServices;

namespace Avalonia.Impeller.Platform;

// ============================================================================
// macOS ObjC runtime 互操作面（车道 B，2026-11-20）——MoltenVK + 自建 CAMetalLayer
// 路线的最底层。只做四件事：objc_getClass / sel_registerName / objc_msgSend 家族
// / objc 释放。所有调用方（ImpellerMacMetalLayer / ImpellerMacMoltenVk /
// ImpellerVulkanProbe 的 NSView 分支）都先过 OperatingSystem.IsMacOS() 门，
// 本文件不做自己的门——这样"门在哪"只有一个答案（能力门控纪律见
// ImpellerMacMetalLayer 的类注释）。
//
// Windows/Linux 上的安全性：DllImport 是**懒解析**的——本文件声明的
// "libobjc.dylib" 在非 macOS 宿主上从不被调用，就从不被加载（任务纪律：
// 用 DllImport 字符串即可，Windows 上不加载就不炸）。与之相对，Vulkan 侧的
// vkCreateMetalSurfaceEXT 走 ImpellerVulkanNative 的 vkGetInstanceProcAddr
// 动态解析骨架，绝无静态 DllImport。
//
// objc_msgSend 变体纪律（“stret 双版本按返回类型分治”）：objc_msgSend 不是
// 一个函数而是一族入口，选错变体 = 栈损坏（无托管异常，直接 fail-fast）。
//   * 指针/对象/void/标量整型返回 → objc_msgSend 本尊；
//   * BOOL（ObjC 的 signed char，8 位）返回 → objc_msgSend 本尊 + U1 编组；
//   * 结构体返回 → x86_64 必须走 objc_msgSend_stret（返回缓冲区是第一个
//     隐藏参数）；ARM64 走 objc_msgSend 本尊 + 结构体返回签名（隐藏 x8
//     指针，.NET 按平台 C ABI 编组）。按 ProcessArchitecture 在
//     RectMessage/DoubleMessage 包装里二选一。
//   * 浮点返回（CGFloat）→ x86_64 走 objc_msgSend_fpret；ARM64 走本尊。
//   * 结构体**参数**（setFrame: 的 NSRect / setDrawableSize: 的 CGSize）
//     两个架构都按 C ABI 按值传（≤16 字节进寄存器、更大走内存），.NET 的
//     按值结构体编组与之相符。
//
// ---- 静态确证的 ABI 事实（2026-11-21 平台+macOS 车道逐条确证，无真机依赖）----
// 依据分三层： objc 运行时源/文档（objc4 的 objc-msg-x86_64.s、
// objc-msg-arm64.s 与《Objective-C Runtime Programming Guide》）； 平台
// C ABI（SysV AMD64 psABI / AAPCS64）； .NET 的 Unix 结构体编组实现
// （System.Numerics/interop 对 blittable 结构按上述 ABI 分类传参）。
//   1. CGFloat == double：CoreGraphics/CGBase.h 在 __LP64__ 下
//      `typedef double CGFloat`——.NET 的 macOS 目标只有 64 位，CGSize=16B /
//      对齐 8、NSRect=32B / 对齐 8（MacAbiFactsTests 钉 Marshal.SizeOf）。
//   2. ObjC BOOL == signed char（objc/objc.h `typedef signed char BOOL`，
//      8 位）——所以 BOOL 参数/返回一律 U1 编组（本文件的 msg_send_void_bool /
//      msg_send_bool_ptr 已按此写）。
//   3. x86_64 结构体返回 >16B（NSRect=32B 属 MEMORY 类）必须走
//      objc_msgSend_stret：返回缓冲区是**第一个隐藏参数**（rdi=返回缓冲区，
//      rsi=self，rdx=_cmd）——本文件 msg_send_stret_nsrect 的
//      (out NSRect, IntPtr, IntPtr) 签名与之逐位对应。
//   4. ARM64 objc 运行时**不存在** objc_msgSend_stret / objc_msgSend_fpret
//      两个入口（objc4 源：arm64 一切返回都走本尊；结构体返回按 AAPCS64 用
//      隐藏 x8 间接结果寄存器——.NET 的结构体返回 DllImport 正是此 lowering）
//      ——RectMessage/DoubleMessage 的按架构分派是唯一正确形状。
//   5. x86_64 double 返回走 objc_msgSend_fpret（FP 结果走 xmm0 而非 rax，
//      混用即错）；ARM64 无此变体（见 4）。
//   6. 按值 CGSize 参数（16B 两个 double）：SysV 分类 = 两个 SSE eightbyte
//      → xmm0/xmm1（receiver/sel 走整数寄存器不占向量位）；ARM64 ≤16B 走
//      v0/v1。clang 编译的 IMP 期望同一落位。
//   7. 按值 NSRect 参数（32B > 16B）：SysV MEMORY 类 → 按值压栈；ARM64 →
//      caller 分配的间接引用。两个 ABI 下 .NET 对 blittable 结构的按值
//      传参与之同形。
//
// 上述 1-5（分派选择与布局）无需真机即成立；6-7 的“分类”成立，但
// **.NET 编组 stub 与 objc 转发 thunk 的端到端对撞**仍只能真机证明——
// 任何错配的表现是栈损坏（fail-fast），try/catch 只能兜住管理侧错误。
// TODO(MAC-VERIFY): M1（16 处标记的唯一 canonical 项，2026-11-21 归并）：
// 全部结构体编组四族（NSRect 返回双版 / NSRect·CGSize 按值参数 / CGFloat
// fpret 双版 / BOOL U1）在真机 x86_64 与 arm64 各跑一遍。验证脚本（任一台
// mac，期望输出逐条列出）：
//   AVALONIA_IMPELLER_RENDERER=impeller DASHSTUDIO_RENDERER_PROBE=vkdeep \
//     dotnet run --project samples/Impeller.Sample
//   ProbeLog 期望依次出现：
//     probe-vk: context OK (…device(s)…)          ← objc_getClass/new 无栈崩
//     mac-metal-layer: frame synced to bounds …   ← NSRect 返回（stret/x8）+
//                                                    setFrame: 按值参数（32B 栈传）
//     mac-metal-layer: attach strategy …          ← BOOL U1 的 isKindOfClass:/
//                                                    setWantsLayer: 往返
//   交换链真出现（swapchain OK / draw=True present=True）= setDrawableSize:
//   的 16B 双 double 参数真的按 SSE 对撞成功（MoltenVK 读不到尺寸即 create
//   失败）。x86_64 与 arm64（Rosetta 与原生）各一遍——任何栈损坏都是
//   fail-fast 崩溃而非异常，跑完全链无崩溃 + 上述诊断行齐 = 四族编组全过。
// （详细命令行/期望输出也进 docs/audit/2026-11-21/impeller-lane-platform-report.md）
// ============================================================================

/// <summary>Raw libobjc.dylib P/Invoke surface for the macOS MoltenVK lane.
/// Never called off macOS (every entry point in
/// <see cref="ImpellerMacMetalLayer"/> is OS-gated first); the DllImport
/// library resolves lazily at FIRST CALL, so merely declaring these stubs on a
/// Windows/Linux host is free.</summary>
internal static class ImpellerMacInterop
{
    // ---- classes & selectors ------------------------------------------------

    [DllImport("libobjc.dylib")]
    private static extern IntPtr objc_getClass(string name);

    [DllImport("libobjc.dylib")]
    private static extern IntPtr sel_registerName(string name);

    /// <summary>Looks up an ObjC class by name (null when absent — the honest
    /// gate for "this macOS is too old / too new").</summary>
    public static IntPtr GetClass(string name) => objc_getClass(name);

    /// <summary>Registers (or finds) a selector. Cached by callers in static
    /// fields — selector pointers are process-stable.</summary>
    public static IntPtr RegisterSel(string name) => sel_registerName(name);

    // ---- struct layouts (CGFloat == double on every supported macOS arch) ---

    /// <summary>CGSize — two CGFloats (width, height). Used for
    /// CAMetalLayer drawableSize.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CGSize
    {
        public double Width;
        public double Height;

        public CGSize(double width, double height) { Width = width; Height = height; }
    }

    /// <summary>NSRect == CGRect — origin (x, y) + size (width, height), four
    /// CGFloats. Used for NSView bounds/frame and CALayer setFrame.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NSRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;
    }

    // ---- objc_msgSend: id / pointer returns ---------------------------------

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr msg_send_id(IntPtr receiver, IntPtr sel);

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr msg_send_id_ptr(IntPtr receiver, IntPtr sel, IntPtr arg);

    /// <summary>No-arg message returning id/pointer ("layer", "new", …).</summary>
    public static IntPtr IdMessage(IntPtr receiver, IntPtr sel) => msg_send_id(receiver, sel);

    /// <summary>Pointer-argument message returning id/pointer ("setLayer:",
    /// "addSublayer:", "isKindOfClass:" with a Class argument).</summary>
    public static IntPtr IdMessage(IntPtr receiver, IntPtr sel, IntPtr arg) => msg_send_id_ptr(receiver, sel, arg);

    // ---- objc_msgSend: void returns ------------------------------------------

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern void msg_send_void(IntPtr receiver, IntPtr sel);

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern void msg_send_void_ptr(IntPtr receiver, IntPtr sel, IntPtr arg);

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern void msg_send_void_bool(IntPtr receiver, IntPtr sel, [MarshalAs(UnmanagedType.U1)] bool arg);

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern void msg_send_void_double(IntPtr receiver, IntPtr sel, double arg);

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern void msg_send_void_cgsize(IntPtr receiver, IntPtr sel, CGSize size);

    // 静态事实 6（类头）：16B 双 double → SysV 两个 SSE eightbyte（xmm0/xmm1）/
    // ARM64 v0/v1。端到端对撞归 M1（类头 TODO(MAC-VERIFY) 的验证脚本）。

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern void msg_send_void_nsrect(IntPtr receiver, IntPtr sel, NSRect rect);

    // 静态事实 7（类头）：32B > 16B → SysV MEMORY 按值压栈 / ARM64 间接引用。
    // 端到端对撞归 M1。

    /// <summary>No-arg, no-result message ("release").</summary>
    public static void VoidMessage(IntPtr receiver, IntPtr sel) => msg_send_void(receiver, sel);

    /// <summary>Pointer-argument, no-result message.</summary>
    public static void VoidMessage(IntPtr receiver, IntPtr sel, IntPtr arg) => msg_send_void_ptr(receiver, sel, arg);

    /// <summary>BOOL-argument, no-result message ("setWantsLayer:" — ObjC BOOL
    /// is a signed char, hence the explicit U1 marshaling).</summary>
    public static void VoidMessage(IntPtr receiver, IntPtr sel, bool arg) => msg_send_void_bool(receiver, sel, arg);

    /// <summary>CGFloat-argument, no-result message ("setContentsScale:").
    /// Safe on both architectures: a lone double rides in a vector register
    /// under both calling conventions.</summary>
    public static void VoidMessage(IntPtr receiver, IntPtr sel, double arg) => msg_send_void_double(receiver, sel, arg);

    /// <summary>CGSize-argument, no-result message ("setDrawableSize:") —
    /// static fact 6 applies; machine exercise tracked by M1 (class-head
    /// TODO(MAC-VERIFY)).</summary>
    public static void VoidMessage(IntPtr receiver, IntPtr sel, CGSize arg) => msg_send_void_cgsize(receiver, sel, arg);

    /// <summary>NSRect-argument, no-result message ("setFrame:") — static
    /// fact 7 applies; machine exercise tracked by M1.</summary>
    public static void VoidMessage(IntPtr receiver, IntPtr sel, NSRect arg) => msg_send_void_nsrect(receiver, sel, arg);

    // ---- objc_msgSend: BOOL returns -------------------------------------------

    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool msg_send_bool_ptr(IntPtr receiver, IntPtr sel, IntPtr arg);

    /// <summary>Pointer-argument message returning ObjC BOOL
    /// ("isKindOfClass:").</summary>
    public static bool BoolMessage(IntPtr receiver, IntPtr sel, IntPtr arg) => msg_send_bool_ptr(receiver, sel, arg);

    // ---- objc_msgSend: NSRect returns — stret 双版本按架构分治 ------------------

    // x86_64: large struct returns go through objc_msgSend_stret with the
    // return buffer as the FIRST (hidden) argument.
    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend_stret")]
    private static extern void msg_send_stret_nsrect(out NSRect result, IntPtr receiver, IntPtr sel);

    // ARM64: struct returns ride objc_msgSend itself (hidden x8 result
    // pointer; .NET lowers a struct-returning DllImport accordingly).
    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern NSRect msg_send_nsrect(IntPtr receiver, IntPtr sel);

    // 静态事实 3/4（类头）：分派选择无需真机；端到端对撞归 M1。

    /// <summary>Architecture-dispatching wrapper for a no-arg NSRect-returning
    /// message ("bounds", "frame").</summary>
    public static NSRect RectMessage(IntPtr receiver, IntPtr sel)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return msg_send_nsrect(receiver, sel);
        msg_send_stret_nsrect(out var rect, receiver, sel);
        return rect;
    }

    // ---- objc_msgSend: CGFloat returns — fpret 同一纪律 ------------------------

    // x86_64: floating-point returns go through objc_msgSend_fpret.
    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend_fpret")]
    private static extern double msg_send_fpret_double(IntPtr receiver, IntPtr sel);

    // ARM64: plain objc_msgSend returns doubles in v0.
    [DllImport("libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern double msg_send_double(IntPtr receiver, IntPtr sel);

    /// <summary>Architecture-dispatching wrapper for a no-arg CGFloat-returning
    /// message ("contentsScale") — static facts 4/5 (class head) pin the
    /// dispatch; machine exercise tracked by M1.</summary>
    public static double DoubleMessage(IntPtr receiver, IntPtr sel) =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? msg_send_double(receiver, sel)
            : msg_send_fpret_double(receiver, sel);
}
