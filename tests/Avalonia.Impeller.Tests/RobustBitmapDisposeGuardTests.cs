using System.Runtime.Serialization;
using Avalonia;
using Avalonia.Impeller.Media;
using Avalonia.Impeller.Platform;
using Avalonia.Platform;
using NImpeller;
using Xunit;
using AlphaFormat = Avalonia.Platform.AlphaFormat;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// Robust（2026-11-21，健壮性车道）——位图 Dispose 之后的诚实拒绝。
//
// 基线行为（审计发现）：ImpellerBitmapBase.Dispose 后——
//   * GetTexture 会**静默复活**（重建 RGBA、重新上传、重新入缓存账本）；
//   * 不可变 Lock/Save 经 GetPinnedRgba 同样复活；
//   * 可写位图 Lock 对已 Free 的 _sourcePin 调 AddrOfPinnedObject
//     （GCHandle 未定义行为，实际多半是奇怪的异常，最坏是坏指针）。
// 修复：确定性 use-after-dispose 一律 ObjectDisposedException（对齐 Skia 侧
// 的契约形状）。并发 Dispose/在用仍属调用方 bug（与 Skia 相同），不在本组范围。
//
// 身份语义手法与 R3/LaneD 相同：FormatterServices 伪造 context/texture +
// UploadFactoryForTests 接缝，零 native 调用。挂 "R3 Serial" 集合（进程级
// 缓存与工厂缝不得与并行集合互踩）。
// ============================================================================

[Collection("R3 Serial")]
public sealed class RobustBitmapDisposeGuardTests : IDisposable
{
    private static readonly Vector Dpi96 = new(96, 96);

    private readonly Func<ImpellerContext, ImpellerTextureDescriptor, byte[], ImpellerTexture?>? _savedFactory;
    private readonly List<ImpellerContext> _fabricatedContexts = new();

    public RobustBitmapDisposeGuardTests()
    {
        _savedFactory = ImpellerBitmapBase.UploadFactoryForTests;
        ImpellerBitmapBase.UploadFactoryForTests = static (_, _, _) =>
            (ImpellerTexture)FormatterServices.GetUninitializedObject(typeof(ImpellerTexture));
    }

    public void Dispose()
    {
        ImpellerBitmapBase.UploadFactoryForTests = _savedFactory;
        foreach (var context in _fabricatedContexts)
            ImpellerContextLifetime.NotifyDisposing(context);
    }

    private ImpellerContext TrackContext()
    {
        var context = (ImpellerContext)FormatterServices.GetUninitializedObject(typeof(ImpellerContext));
        _fabricatedContexts.Add(context);
        return context;
    }

    [Fact]
    public void Immutable_GetTexture_AfterDispose_ThrowsInsteadOfReviving()
    {
        var context = TrackContext();
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(1, 1), Dpi96, new byte[4]);
        Assert.NotNull(bitmap.GetTexture(context)); // 活着时正常（上传假件）

        bitmap.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bitmap.GetTexture(context));
        // 基线：这里会重新走上传 + Replace 入账——Dispose 过的对象在缓存账本里
        // 复活，正是要消灭的静默复活。修复后连账本都不该再进：
        Assert.Equal(0, ImpellerTextureCache.TrackedBytes);
    }

    [Fact]
    public void Immutable_Lock_AfterDispose_ThrowsPointed()
    {
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(1, 1), Dpi96, new byte[] { 1, 2, 3, 4 });
        bitmap.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bitmap.Lock());
    }

    [Fact]
    public void Immutable_Save_AfterDispose_ThrowsPointed()
    {
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(1, 1), Dpi96, new byte[] { 1, 2, 3, 4 });
        bitmap.Dispose();
        using var stream = new MemoryStream();
        Assert.Throws<ObjectDisposedException>(() => bitmap.Save(stream, null!));
    }

    [Fact]
    public void Immutable_Snapshot_AfterDispose_ThrowsPointed()
    {
        using var bitmap = new ImpellerBitmapImpl(new PixelSize(1, 1), Dpi96, new byte[] { 1, 2, 3, 4 });
        bitmap.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bitmap.GetRgbaSnapshot());
    }

    [Fact]
    public void Writeable_Lock_AfterDispose_ThrowsInsteadOfFreedHandleUb()
    {
        var bitmap = new ImpellerWriteableBitmapImpl(new PixelSize(2, 2), Dpi96, PixelFormats.Bgra8888, AlphaFormat.Premul);
        bitmap.Dispose();
        // 基线：AddrOfPinnedObject 打在已 Free 的 GCHandle 上——未定义行为；
        // 修复：点名 ObjectDisposedException。
        Assert.Throws<ObjectDisposedException>(() => bitmap.Lock());
    }

    [Fact]
    public void Writeable_LockWhileLive_StillWorks_VersionBumpsOnFrameDispose()
    {
        // 守卫不误伤正常路径：活锁 → 写一个字节 → 帧 Dispose → Version+1。
        using var bitmap = new ImpellerWriteableBitmapImpl(new PixelSize(2, 2), Dpi96, PixelFormats.Bgra8888, AlphaFormat.Premul);
        var versionBefore = bitmap.Version;
        using (var fb = bitmap.Lock())
        {
            Assert.Equal(2 * 4, fb.RowBytes);
            Assert.Equal(2, fb.Size.Width);
            // Bgra8888：写第一个像素的 B 分量（经 Marshal，不开 unsafe）。
            System.Runtime.InteropServices.Marshal.WriteByte(fb.Address, 0, 0x99);
        }

        Assert.Equal(versionBefore + 1, bitmap.Version);
    }
}
