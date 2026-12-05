using System.Runtime.InteropServices;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Diagnostics;

/// <summary>
/// 只读查询 WUDF 10111 是否存在。用于 doctor 的 last_wudf_event_id，
/// 不引入 EventLog 包，也不依赖管理员权限读取安全日志。
/// </summary>
internal static class WudfEventProbe
{
    private const int EvtQueryChannelPath = 0x1;
    private const int EvtQueryReverseDirection = 0x200;
    private const string Channel = "Microsoft-Windows-DriverFrameworks-UserMode/Operational";
    private const string Query = "*[System[(EventID=10111)]]";

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(
        IntPtr session, string path, string query, int flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtNext(
        IntPtr resultSet, int eventArraySize, IntPtr[] eventArray,
        int timeout, int flags, out int returned);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtClose(IntPtr handle);

    public static bool TryGetLastEventId(out uint eventId)
    {
        eventId = 0;

        try
        {
            IntPtr resultSet = EvtQuery(
                IntPtr.Zero, Channel, Query,
                EvtQueryChannelPath | EvtQueryReverseDirection);

            if (resultSet == IntPtr.Zero)
            {
                return false;
            }

            var events = new IntPtr[1];

            try
            {
                if (!EvtNext(resultSet, 1, events, 1000, 0, out int returned) || returned == 0)
                {
                    return false;
                }

                eventId = 10111;
                return true;
            }
            finally
            {
                foreach (IntPtr handle in events)
                {
                    if (handle != IntPtr.Zero)
                    {
                        EvtClose(handle);
                    }
                }

                EvtClose(resultSet);
            }
        }
        catch (Exception exception)
        {
            // wevtapi 不可用时保持 null，不影响 doctor 其他检查。
            LogSink.Debug($"WUDF 事件查询失败: {exception.Message}");
            return false;
        }
    }
}
