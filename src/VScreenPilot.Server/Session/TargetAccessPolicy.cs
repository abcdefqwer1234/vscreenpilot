using System.Text.Json.Nodes;
using VScreenPilot.Errors;
using VScreenPilot.Platform.Ipc;

namespace VScreenPilot.Session;

/// <summary>
/// 统一的目标完整性预检。UIPI 不只是输入问题：Medium 服务端 attach/读取
/// High 窗口时会得到“成功空树”或未移动的假成功，必须在入口明确失败。
/// </summary>
internal static class TargetAccessPolicy
{
    public static bool IsHigherIntegrity(int pid) =>
        pid > 0 &&
        IntegrityCheck.TryCompareIntegrity((uint)pid, out int target, out int self) &&
        target > self;

    public static void RequireAccessible(int pid, IntPtr hwnd, string operation, string stage)
    {
        if (pid <= 0 || !IsHigherIntegrity(pid))
        {
            return;
        }

        IntegrityCheck.TryCompareIntegrity((uint)pid, out int target, out int self);

        throw new ToolException(
            "E_UIPI",
            $"{operation} 被 UIPI 拦截：目标完整性 ({target}) 高于服务端 ({self})",
            new JsonObject
            {
                ["operation"] = operation,
                ["pid"] = pid,
                ["hwnd"] = hwnd == IntPtr.Zero ? null : hwnd.ToInt64(),
                ["target_integrity"] = target,
                ["server_integrity"] = self,
                ["reason"] = "uipi",
            },
            retryable: false,
            hint: "以相同权限运行代理，或使用 physical 模式 + 窄口 elevated broker/UIAccess；physical 本身不解决 UIPI",
            stage: stage);
    }

    public static bool TryDescribe(int pid, out int target, out int self) =>
        IntegrityCheck.TryCompareIntegrity((uint)pid, out target, out self);
}
