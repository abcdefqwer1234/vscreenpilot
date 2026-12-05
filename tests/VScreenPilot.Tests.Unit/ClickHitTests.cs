using VScreenPilot.Json;
using VScreenPilot.Session;
using VScreenPilot.Uia;
using VScreenPilot.Views;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class ClickHitTests
{
    private static UiaElementInfo Row(
        string runtimeId = "r1", int left = 10, int top = 10, int right = 110, int bottom = 30) =>
        new(runtimeId, "宽度", string.Empty, 50029, "DataItem",
            left, top, right, bottom, true, false, 42, "SysListView32");

    private static HitElementView Hit(
        string? runtimeId, string name, string controlType,
        int left, int top, int right, int bottom) =>
        new(name, string.Empty, controlType,
            new BoundsView(left, top, right - left, bottom - top), true, false, runtimeId);

    [Theory]
    [InlineData("center", "center", "value", "label")]
    [InlineData("label", "label", "center", "value")]
    [InlineData("value", "value", "center", "label")]
    public void AttemptOrderTriesRequestedAtFirst(string at, string first, string second, string third)
    {
        Assert.Equal(new[] { first, second, third }, InputClickRefOps.AttemptOrder(at));
    }

    [Fact]
    public void PointForUsesQuarterAndThreeQuarterPositions()
    {
        UiaElementInfo row = Row(left: 100, top: 200, right: 200, bottom: 240);

        Assert.Equal((150, 220), InputClickRefOps.PointFor(row, "center"));
        Assert.Equal((125, 220), InputClickRefOps.PointFor(row, "label"));
        Assert.Equal((175, 220), InputClickRefOps.PointFor(row, "value"));
    }

    [Fact]
    public void RuntimeIdEqualityWins()
    {
        Assert.True(InputClickRefOps.MatchTarget(Hit("r1", "x", "Text", 0, 0, 1, 1), Row("r1")));
        Assert.False(InputClickRefOps.MatchTarget(Hit("r2", "x", "Text", 0, 0, 1, 1), Row("r1")));
    }

    [Fact]
    public void LabelCellInsideRowCountsAsMatch()
    {
        HitElementView hit = Hit(null, "宽度", "Text", 12, 12, 40, 28);

        Assert.True(InputClickRefOps.MatchTarget(hit, Row()));
    }

    [Fact]
    public void LabelCellWithDifferentRuntimeIdStillMatchesByGeometry()
    {
        HitElementView hit = Hit("r2", "宽度", "Text", 12, 12, 40, 28);

        Assert.True(InputClickRefOps.MatchTarget(hit, Row("r1")));
    }

    [Fact]
    public void MsaaRuntimeIdFallsBackToGeometry()
    {
        HitElementView hit = Hit("42", "宽度", "DataItem", 10, 10, 110, 30);

        Assert.True(InputClickRefOps.MatchTarget(hit, Row("msaa:1:2")));
    }

    [Fact]
    public void AdjacentRowDoesNotMatch()
    {
        HitElementView hit = Hit(null, "高度", "DataItem", 10, 32, 110, 52);

        Assert.False(InputClickRefOps.MatchTarget(hit, Row()));
    }

    [Fact]
    public void AdjacentRowWithRuntimeIdsDoesNotMatch()
    {
        HitElementView hit = Hit("r2", "高度", "DataItem", 10, 32, 110, 52);

        Assert.False(InputClickRefOps.MatchTarget(hit, Row("r1")));
    }

    [Fact]
    public void InvalidHitBoundsReturnsUnknownInsteadOfMismatch()
    {
        HitElementView hit = Hit(null, string.Empty, "Edit", 0, 0, 0, 0);

        Assert.Null(InputClickRefOps.MatchTarget(hit, Row()));
    }

    [Fact]
    public void SameNameAndTypeElsewhereDoesNotMatch()
    {
        HitElementView hit = Hit(null, "宽度", "DataItem", 400, 400, 500, 420);

        Assert.False(InputClickRefOps.MatchTarget(hit, Row()));
    }

    [Fact]
    public void WideDataRowPrefersLabelPoint()
    {
        Assert.True(InputClickRefOps.PreferLabel(Row()));
        Assert.False(InputClickRefOps.PreferLabel(
            Row(left: 10, top: 10, right: 60, bottom: 30)));
    }

    [Fact]
    public void PointForClampsOnePixelElements()
    {
        UiaElementInfo tiny = Row(left: 100, top: 200, right: 101, bottom: 201);

        Assert.Equal((100, 200), InputClickRefOps.PointFor(tiny, "center"));
        Assert.Equal((100, 200), InputClickRefOps.PointFor(tiny, "label"));
        Assert.Equal((100, 200), InputClickRefOps.PointFor(tiny, "value"));
    }

    [Fact]
    public void ClickRefViewSerializesAttemptsAndHitMatch()
    {
        var view = new ClickRefView(
            Clicked: true,
            Ref: "e1",
            Channel: null,
            X: 15,
            Y: 20,
            Button: "left",
            Clicks: 1,
            Mode: "auto",
            Method: "message_click",
            Pattern: null,
            InjectMs: 1.0,
            DurationMs: 2.0,
            Verified: false,
            KeepForeground: false,
            Refreshed: true,
            Observed: new ElementObservedView(true, true, null, null, null),
            Bounds: null,
            Detail: null,
            Hint: null,
            HitElement: Hit("r1", "宽度", "DataItem", 10, 10, 110, 30),
            SuspectNoop: true,
            Attempts:
            [
                new ClickAttemptView(15, 20, "center", "message_click",
                    Hit("r1", "宽度", "DataItem", 10, 10, 110, 30), true),
            ],
            HitMatch: true,
            HitSource: "uia");

        string json = VspJson.ToText(view);

        Assert.Contains("\"attempts\":[", json);
        Assert.Contains("\"at\":\"center\"", json);
        Assert.Contains("\"hit_match\":true", json);
        Assert.Contains("\"hit_source\":\"uia\"", json);
        Assert.Contains("\"suspect_noop\":true", json);
    }
}
