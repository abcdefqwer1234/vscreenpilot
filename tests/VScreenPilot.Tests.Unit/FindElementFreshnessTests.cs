using VScreenPilot.Json;
using VScreenPilot.Session;
using VScreenPilot.Uia;
using VScreenPilot.Views;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class FindElementFreshnessTests
{
    private static UiaElementInfo Info(
        string name = "宽度", string value = "688",
        int left = 10, int top = 10, int right = 110, int bottom = 30) =>
        new("r1", name, "auto", 50029, "DataItem",
            left, top, right, bottom, true, false, 42, "SysListView32", Value: value);

    private static UiaElementObservation Observation(
        bool? toggle = null, bool? selected = null, bool? expanded = null) =>
        new(toggle, selected, expanded, null, Array.Empty<string>());

    [Fact]
    public void FindQueryDefaultsToLiveAndNoValues()
    {
        var query = new FindQuery(null, null, null, "exact", 0, false, 20, false, null);

        Assert.Equal("live", query.Freshness);
        Assert.Equal("auto", query.Backend);
        Assert.False(query.IncludeValues);
        Assert.False(query.Refresh);
        Assert.Equal(100, query.QuietMs);
    }

    [Fact]
    public void FingerprintIsStableForSameState()
    {
        Assert.Equal(
            ElementFinder.Fingerprint(Info(), Observation(selected: true)),
            ElementFinder.Fingerprint(Info(), Observation(selected: true)));
    }

    [Fact]
    public void FingerprintChangesWhenValueOrBoundsChange()
    {
        string baseline = ElementFinder.Fingerprint(Info(), Observation());

        Assert.NotEqual(baseline, ElementFinder.Fingerprint(Info(value: "689"), Observation()));
        Assert.NotEqual(
            baseline,
            ElementFinder.Fingerprint(Info(left: 11), Observation()));
        Assert.NotEqual(
            baseline,
            ElementFinder.Fingerprint(Info(), Observation(selected: true)));
    }

    [Fact]
    public void FindItemSerializesValueSourceAndReadable()
    {
        var item = new FindElementItemView(
            "宽度", "auto", "DataItem",
            new BoundsView(10, 10, 100, 20), true, false, true,
            "688", "e1", 1, false, "uia-value", true);

        string json = VspJson.ToText(item);

        Assert.Contains("\"value\":\"688\"", json);
        Assert.Contains("\"source\":\"uia-value\"", json);
        Assert.Contains("\"readable\":true", json);
    }

    [Fact]
    public void FindViewSerializesStableWarningsAndGeneration()
    {
        var view = new FindElementView(
            "宽度", "auto", "DataItem",
            new BoundsView(10, 10, 100, 20), true, false, true,
            "688", "e1", "exact", null, "auto", 0, 1, false, "s1",
            Stable: false,
            Warnings: ["ui_not_stable"],
            SnapshotGeneration: 7);

        string json = VspJson.ToText(view);

        Assert.Contains("\"stable\":false", json);
        Assert.Contains("\"ui_not_stable\"", json);
        Assert.Contains("\"snapshot_generation\":7", json);
    }
}
