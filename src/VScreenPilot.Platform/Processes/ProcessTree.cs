using VScreenPilot.Interop;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Platform.Processes;

/// <summary>
/// 轻量进程树快照。安装器常见形态是 Setup.exe 启动 CommonInstall.exe，
/// 真正的 UI 属于子进程；只按启动 pid 找窗口会等满 wait_ms。
/// </summary>
public static class ProcessTree
{
    public static IReadOnlyDictionary<int, int> Snapshot()
    {
        var parents = new Dictionary<int, int>();
        IntPtr snapshot = NativeMethods.CreateToolhelp32Snapshot(
            NativeMethods.Th32csSnapProcess, 0);

        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            return parents;
        }

        try
        {
            var entry = new NativeMethods.PROCESSENTRY32W
            {
                dwSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>(),
                szExeFile = string.Empty,
            };

            if (!NativeMethods.Process32FirstW(snapshot, ref entry))
            {
                return parents;
            }

            do
            {
                parents[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
            }
            while (NativeMethods.Process32NextW(snapshot, ref entry));
        }
        catch (Exception exception)
        {
            LogSink.Debug($"进程树枚举失败: {exception.Message}");
        }
        finally
        {
            NativeMethods.CloseHandle(snapshot);
        }

        return parents;
    }

    /// <summary>返回 rootPid 自身 + 所有后代 pid。</summary>
    public static HashSet<int> Descendants(int rootPid, IReadOnlyDictionary<int, int>? snapshot = null)
    {
        var result = new HashSet<int>();

        if (rootPid <= 0)
        {
            return result;
        }

        result.Add(rootPid);
        IReadOnlyDictionary<int, int> parents = snapshot ?? Snapshot();
        bool changed;

        do
        {
            changed = false;

            foreach ((int pid, int parentPid) in parents)
            {
                if (!result.Contains(pid) && result.Contains(parentPid))
                {
                    result.Add(pid);
                    changed = true;
                }
            }
        }
        while (changed);

        return result;
    }

    public static int? ParentOf(int pid)
    {
        IReadOnlyDictionary<int, int> parents = Snapshot();
        return parents.TryGetValue(pid, out int parent) && parent > 0 ? parent : null;
    }
}
