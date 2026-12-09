using VScreenPilot.Errors;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Session;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class InputDisplayGuardTests
{
    [Fact]
    public void WriteTextVerifiedStopsWhenDisplayIsNotReady()
    {
        var session = new InputSessionContext(
            new LogRing(capacity: 16, fileEnabled: false),
            new ClientSessionRegistry(),
            () => CancellationToken.None);

        var focus = new InputFocusContext(
            null!, null!, null!, null!, null!, null!, null!, null!);

        var display = new InputDisplayContext(
            null!, null!, null!, null!, null!,
            () => true,
            () => false,
            () => "failed");

        var element = new InputElementContext(null!, null!, null!, null!, null!, null!);
        var uia = new InputUiaContext(null!, null!, null!);

        var router = new InputRouter(session, focus, display, element, uia);

        ToolException ex = Assert.Throws<ToolException>(() =>
            router.TextOps.WriteTextVerified(
                null!, null, new TextWriteRequest("abc", Replace: false, TimeoutMs: 1000)));

        Assert.Equal("E_VDD_RECOVERY_REQUIRED", ex.Code);
        Assert.Equal("display", ex.Stage);
        Assert.Equal(false, ex.Retryable);
        Assert.NotNull(ex.Details);
        string details = ex.Details!.ToJsonString();
        Assert.Contains("\"display_state\"", details);
        Assert.Contains("failed", details);
    }
}
