using Avalonia.Impeller;
using Xunit;

namespace Avalonia.Impeller.Tests;

// ============================================================================
// L12 → L13 委托（lane-queue/L12-shared.md §2，2026-11-23）：给
// UseImpellerRuntimeFallback 的运行期兜底补两类证人。L12 按纪律禁跑
// dotnet test，本文件按其精确规格编写并实跑。
//
// 契约的两半：
//   1. 武装（RuntimeFallbackArmed=true）时，渲染核心工厂在 Initialize 里抛
//      异常 → 诊断记 runtime-fallback: 行 → Describe() 变成
//      "Skia (Impeller fallback: Impeller render-core initialization failed…"
//      → SkiaRestore.TryRestore()：恢复成功则 Initialize 安静返回；恢复不可
//      能（Skia 未部署/被裁剪）则**原异常重抛**并留 "skia restore unavailable"
//      行——两个结局都是契约，测试按本机实际落点断言对应那一半。
//   2. 未武装保持响亮：异常原样传播（"misuse must be loud" 的另一半）。
//
// IL 事实（L12 已用反射探针核实，此处不再猜）：12.1.1 的
// Avalonia.Skia.SkiaPlatform.Initialize 有两个重载（无参 + SkiaOptions）；
// SkiaRestore.Prime 已按"参数less + void 返回"显式筛选——本文件不碰那层
// 反射，只消费 RuntimeFallbackArmed/SkiaRestore.State/ProbeLog 这些可见面。
//
// 静态还原纪律：RuntimeFallbackArmed、已注册的 integration、以及 SkiaRestore
// 的 primed 状态都是进程级——每个用例 try/finally 还原（SkiaRestore 没有
// unprime 接口；本用例不调 Prime，只经 Initialize 的失败路径触发，其缓存
// 的委托指向 SkiaPlatform.Initialize——重跑幂等，无需还原语义不受影响）。
// ============================================================================

public sealed class RuntimeFallbackWitnessTests
{
    private readonly ITestOutputHelper _log;
    public RuntimeFallbackWitnessTests(ITestOutputHelper log) => _log = log;

    private const string BoomMessage = "L12-witness factory failure";

    private static ImpellerRenderIntegration ThrowingIntegration() => new()
    {
        Name = "L12-witness-throwing-core",
        RenderInterfaceFactory = () => throw new InvalidOperationException(BoomMessage),
    };

    [Fact]
    public void Armed_FactoryFailure_EitherRestoresSkiaOrRethrowsLoudly()
    {
        var savedArmed = ImpellerPlatformBackend.RuntimeFallbackArmed;
        var savedIntegration = ImpellerBackendDiagnostics.TryGetIntegration();
        ImpellerPlatformBackend.RuntimeFallbackArmed = true;
        ImpellerBackendDiagnostics.RegisterIntegration(ThrowingIntegration());
        try
        {
            Exception? rethrown = null;
            try
            {
                ImpellerPlatformBackend.Initialize();
            }
            catch (Exception ex)
            {
                rethrown = ex;
            }

            // 公共契约（两个结局都必须成立）：
            // ① 决策已被改写为 Skia 回落，且原因点名 render-core 初始化失败；
            Assert.StartsWith(
                "Skia (Impeller fallback: Impeller render-core initialization failed",
                ImpellerBackendDiagnostics.Describe(),
                StringComparison.Ordinal);
            // ② ProbeLog 留下 runtime-fallback: 行（兜底发生过的可观测证据）。
            Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                l => l.StartsWith("runtime-fallback:", StringComparison.Ordinal));

            _log.WriteLine($"[L12-witness] outcome: {(rethrown is null ? "A (Skia restored in-process)" : $"B (rethrow; SkiaRestore.State={SkiaRestore.State})")}");
            if (rethrown is null)
            {
                // 结局 A：Skia 在本进程内恢复成功（测试宿主能把 Avalonia.Skia
                // 装载进来时）——Initialize 安静返回，且恢复动作本身有日志。
                Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                    l => l.Contains("Avalonia.Skia rendering subsystem restored", StringComparison.Ordinal));
            }
            else
            {
                // 结局 B：Skia 恢复不可用（无 Skia 部署/裁剪/解析失败）——原异常
                // 原样重抛（不是包装过的），且 ProbeLog 点名恢复不可用。
                var invalid = Assert.IsType<InvalidOperationException>(rethrown);
                Assert.Equal(BoomMessage, invalid.Message);
                Assert.Contains(ImpellerBackendDiagnostics.ProbeLog,
                    l => l.Contains("skia restore unavailable", StringComparison.Ordinal)
                         || l.Contains("cannot restore Skia", StringComparison.Ordinal));
            }
        }
        finally
        {
            ImpellerPlatformBackend.RuntimeFallbackArmed = savedArmed;
            // 2026-11-24：savedIntegration=null（本进程从无 integration）时必须
            // 显式清除本用例注册的那个——只恢复非 null 会把 ThrowingIntegration
            // 永久留在进程里，字母序后跑的 selector 降级判定全部被污染
            // （ImpellerRequest_Without_Integration 假红）。
            ImpellerBackendDiagnostics.RestoreIntegration(savedIntegration);
        }
    }

    [Fact]
    public void NotArmed_FactoryFailure_PropagatesUntouched()
    {
        var savedArmed = ImpellerPlatformBackend.RuntimeFallbackArmed;
        var savedIntegration = ImpellerBackendDiagnostics.TryGetIntegration();
        ImpellerPlatformBackend.RuntimeFallbackArmed = false;
        ImpellerBackendDiagnostics.RegisterIntegration(ThrowingIntegration());
        var logCountBefore = ImpellerBackendDiagnostics.ProbeLog.Count;
        try
        {
            // 既有"misuse must be loud"契约的另一半：未武装时异常原样出
            // Initialize——类型与消息都不得被兜底路径吞掉或包装。
            var ex = Assert.Throws<InvalidOperationException>(ImpellerPlatformBackend.Initialize);
            Assert.Equal(BoomMessage, ex.Message);
            // 未武装路径不产生 runtime-fallback 行（ProbeLog 是进程累积的，
            // 只检查本用例新增的尾巴——武装用例/别的类留下的行不算）。
            var added = ImpellerBackendDiagnostics.ProbeLog.Skip(logCountBefore).ToList();
            Assert.DoesNotContain(added,
                l => l.StartsWith("runtime-fallback:", StringComparison.Ordinal));
        }
        finally
        {
            ImpellerPlatformBackend.RuntimeFallbackArmed = savedArmed;
            // 2026-11-24：savedIntegration=null（本进程从无 integration）时必须
            // 显式清除本用例注册的那个——只恢复非 null 会把 ThrowingIntegration
            // 永久留在进程里，字母序后跑的 selector 降级判定全部被污染
            // （ImpellerRequest_Without_Integration 假红）。
            ImpellerBackendDiagnostics.RestoreIntegration(savedIntegration);
        }
    }
}
