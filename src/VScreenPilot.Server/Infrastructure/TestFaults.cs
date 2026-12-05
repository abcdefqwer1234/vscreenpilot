#if DEBUG
namespace VScreenPilot.Server.Infrastructure;

/// <summary>
/// 仅 Debug 构建启用的可控故障注入。用于在没有真实 VDD 崩溃的情况下
/// 验证 capture_screen 的丢屏快速失败路径；Release 构建不会编译这段代码。
/// </summary>
internal static class TestFaults
{
    private static readonly bool Enabled = string.Equals(
        Environment.GetEnvironmentVariable("VSP_TEST_MODE"), "1", StringComparison.Ordinal);

    public static string DisplayLostFlagPath { get; } =
        Path.Combine(Path.GetTempPath(), "vsp-test-display-lost.flag");

    public static bool DisplayLost => Enabled && File.Exists(DisplayLostFlagPath);
}
#endif
