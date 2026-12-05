using VScreenPilot.Interop;
using VScreenPilot.Platform.Displays;

namespace VScreenPilot.Session;

/// <summary>
/// 恢复 placement 时避免把窗口放回已不存在的虚拟屏。
/// 优先保留原位置；只有目标显示器不存在或中心点不在任何显示器内时才 clamp 到主屏。
/// </summary>
internal static class WindowPlacementClamp
{
    public static NativeMethods.WINDOWPLACEMENT ToPrimaryIfOffscreen(
        NativeMethods.WINDOWPLACEMENT placement,
        IReadOnlyList<DisplayInfo> displays,
        string? preferredDevice = null)
    {
        if (displays.Count == 0)
        {
            return placement;
        }

        DisplayInfo primary = displays.FirstOrDefault(display => display.Primary) ?? displays[0];
        bool deviceExists = string.IsNullOrWhiteSpace(preferredDevice) ||
                            displays.Any(display => string.Equals(
                                display.DeviceName, preferredDevice, StringComparison.OrdinalIgnoreCase));
        NativeMethods.RECT rect = placement.normalPosition;
        long centerX = (rect.Left + rect.Right) / 2L;
        long centerY = (rect.Top + rect.Bottom) / 2L;
        bool inside = displays.Any(display =>
            centerX >= display.X &&
            centerX < (long)display.X + display.Width &&
            centerY >= display.Y &&
            centerY < (long)display.Y + display.Height);

        if (deviceExists && inside)
        {
            return placement;
        }

        int width = Math.Max(1, rect.Right - rect.Left);
        int height = Math.Max(1, rect.Bottom - rect.Top);
        int x = Math.Clamp(
            rect.Left, primary.X,
            Math.Max(primary.X, primary.X + primary.Width - width));
        int y = Math.Clamp(
            rect.Top, primary.Y,
            Math.Max(primary.Y, primary.Y + primary.Height - height));
        placement.normalPosition = new NativeMethods.RECT
        {
            Left = x,
            Top = y,
            Right = x + width,
            Bottom = y + height,
        };

        return placement;
    }
}
