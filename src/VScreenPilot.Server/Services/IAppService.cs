using VScreenPilot.Session;
using VScreenPilot.Views;

namespace VScreenPilot.Services;

/// <summary>应用启动/归位。</summary>
internal interface IAppService
{
    LaunchOrPlaceView LaunchOrPlace(AppLaunchRequest request);
}

internal sealed class AppToolService : IAppService
{
    private readonly SessionManager _session;

    public AppToolService(SessionManager session) => _session = session;

    public LaunchOrPlaceView LaunchOrPlace(AppLaunchRequest request) =>
        _session.AppOps.LaunchOrPlaceApp(new LaunchRequest(
            request.Path,
            request.Window,
            request.Args,
            request.Pid,
            new LaunchOptions(
                request.WaitMs, request.NewInstance, request.EnsureDocument,
                request.Place, request.Maximize, request.OnNoWindow, request.Lifecycle, request.Fit,
                request.PositionGuard, request.CloseOnRelease, request.Takeover, request.AttachOnly,
                request.Ownership, request.ClosePolicy, request.PositionGuardTtlMs))
        {
            Hwnd = request.Hwnd,
        });
}
