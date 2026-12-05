using System.Runtime.InteropServices;
using System.Text;

namespace VScreenPilot.Uia;

/// <summary>
/// 旧 Win32 控件的文本读取。跨进程消息必须用 SendMessageTimeout，
/// 否则一个卡死的目标窗口会拖住 daemon 的整个 UIA worker。
/// </summary>
internal static class Win32TextProvider
{
    private const uint WmGetText = 0x000D;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint SmtoBlock = 0x0001;
    private const int MaxTextChars = 65536;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hwnd,
        uint message,
        IntPtr wParam,
        StringBuilder lParam,
        uint flags,
        uint timeout,
        out IntPtr result);

    /// <summary>读取屏幕点下最具体子窗口的文本。</summary>
    public static string? ReadAtPoint(int x, int y)
    {
        IntPtr hwnd = WindowFromPoint(new NativePoint { X = x, Y = y });
        return ReadWindowText(hwnd);
    }

    /// <summary>读取子窗口/顶层窗口文本；空字符串按“不可读”处理。</summary>
    public static string? ReadWindowText(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        var buffer = new StringBuilder(MaxTextChars);

        try
        {
            _ = SendMessageTimeoutW(
                hwnd, WmGetText, (IntPtr)buffer.Capacity, buffer,
                SmtoAbortIfHung | SmtoBlock, 500, out _);
        }
        catch (Exception exception) when (
            exception is EntryPointNotFoundException or DllNotFoundException)
        {
            // 非 Windows 或受限环境：继续尝试 GetWindowText。
        }

        string text = buffer.ToString();

        if (!string.IsNullOrEmpty(text))
        {
            return text;
        }

        int length = GetWindowTextW(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : null;
    }
}
