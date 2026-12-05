using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using VScreenPilot.Server.Infrastructure;

namespace VScreenPilot.Ipc;

/// <summary>
/// 创建允许同用户 Medium 客户端连接的高完整性 broker 管道。
/// 默认 NamedPipeServerStream 会把管道标成创建者的完整性级别（High），
/// Medium 客户端即使 DACL 允许也会被强制完整性标签拒绝；这里显式把
/// 管道标签设为 Medium，并保留 CurrentUserOnly 的等价 DACL。
/// </summary>
internal static class BrokerPipeFactory
{
    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint PipeTypeByte = 0x00000000;
    private const uint PipeReadModeByte = 0x00000000;
    private const uint PipeWait = 0x00000000;
    private const uint SddlRevision1 = 1;

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateNamedPipe(
        string name,
        uint openMode,
        uint pipeMode,
        uint maxInstances,
        uint outBufferSize,
        uint inBufferSize,
        uint defaultTimeout,
        ref SecurityAttributes securityAttributes);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor,
        uint stringSecurityDescriptorLength,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(
        string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        bool disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    internal static NamedPipeServerStream Create(string pipeName, int maxInstances, LogRing log)
    {
        if (TryCreateWithMediumLabel(pipeName, maxInstances, log, out NamedPipeServerStream? stream))
        {
            return stream!;
        }

        log.Warn("broker 无法设置 Medium 管道标签，回退默认管道（Medium 客户端可能无法连接）");
        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static bool TryCreateWithMediumLabel(
        string pipeName, int maxInstances, LogRing log, out NamedPipeServerStream? stream)
    {
        stream = null;

        try
        {
            string? sid = WindowsIdentity.GetCurrent().User?.Value;

            if (string.IsNullOrWhiteSpace(sid))
            {
                return false;
            }

            // 只允许当前用户、SYSTEM、Administrators；SACL 把管道标签设为 Medium，
            // 这样 Medium 客户端（同一用户）可以连接，Low 仍然不能向上写。
            string sddl =
                $"O:{sid}G:{sid}D:(A;;GA;;;{sid})(A;;GA;;;SY)(A;;GA;;;BA)S:(ML;;NW;;;ME)";

            EnablePrivilege("SeSecurityPrivilege");

            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                    sddl, SddlRevision1, out IntPtr descriptor, out _))
            {
                log.Warn($"broker 构造管道安全描述符失败: Win32 {Marshal.GetLastWin32Error()}");
                return false;
            }

            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = descriptor,
                    InheritHandle = 0,
                };

                IntPtr handle = CreateNamedPipe(
                    @"\\.\pipe\" + pipeName,
                    PipeAccessDuplex | FileFlagOverlapped,
                    PipeTypeByte | PipeReadModeByte | PipeWait,
                    (uint)Math.Clamp(maxInstances, 1, 255),
                    65536,
                    65536,
                    0,
                    ref attributes);

                if (handle == new IntPtr(-1))
                {
                    log.Warn($"broker 创建带标签管道失败: Win32 {Marshal.GetLastWin32Error()}");
                    return false;
                }

                var safe = new SafePipeHandle(handle, ownsHandle: true);
                stream = new NamedPipeServerStream(
                    PipeDirection.InOut, isAsync: true, isConnected: false, safe);
                return true;
            }
            finally
            {
                LocalFree(descriptor);
            }
        }
        catch (Exception exception)
        {
            log.Warn($"broker 创建带标签管道异常: {exception.Message}");
            return false;
        }
    }

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(
                GetCurrentProcess(),
                TokenAdjustPrivileges | TokenQuery,
                out IntPtr token))
        {
            return;
        }

        try
        {
            if (!LookupPrivilegeValue(null, name, out Luid luid))
            {
                return;
            }

            var state = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled,
            };

            AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }
}
