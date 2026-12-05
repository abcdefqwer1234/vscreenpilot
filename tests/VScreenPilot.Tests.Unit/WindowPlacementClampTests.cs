using VScreenPilot.Interop;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class WindowPlacementClampTests
{
    private static DisplayInfo Primary() => new(
        @"\\.\DISPLAY1", "primary", "id1", true, true, 0, 0, 1920, 1080, 60, 96);

    private static NativeMethods.WINDOWPLACEMENT Placement(
        int left, int top, int right, int bottom) => new()
        {
            length = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
            normalPosition = new NativeMethods.RECT
            {
                Left = left,
                Top = top,
                Right = right,
                Bottom = bottom,
            },
        };

    [Fact]
    public void OnScreenPlacementIsKept()
    {
        NativeMethods.WINDOWPLACEMENT result = WindowPlacementClamp.ToPrimaryIfOffscreen(
            Placement(100, 100, 600, 500), new[] { Primary() }, @"\\.\DISPLAY1");

        Assert.Equal(100, result.normalPosition.Left);
        Assert.Equal(100, result.normalPosition.Top);
    }

    [Fact]
    public void OffScreenPlacementIsClampedToPrimary()
    {
        NativeMethods.WINDOWPLACEMENT result = WindowPlacementClamp.ToPrimaryIfOffscreen(
            Placement(2000, 0, 3000, 500), new[] { Primary() }, @"\\.\DISPLAY1");

        Assert.InRange(result.normalPosition.Left, 0, 920);
        Assert.Equal(1000, result.normalPosition.Right - result.normalPosition.Left);
    }

    [Fact]
    public void MissingPreferredDeviceClampsEvenWhenCenterLooksInside()
    {
        NativeMethods.WINDOWPLACEMENT result = WindowPlacementClamp.ToPrimaryIfOffscreen(
            Placement(100, 100, 600, 500), new[] { Primary() }, @"\\.\DISPLAY9");

        Assert.Equal(100, result.normalPosition.Left);
        Assert.Equal(100, result.normalPosition.Top);
    }
}
