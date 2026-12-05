using VScreenPilot.Session;
using VScreenPilot.Uia;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class TreePaginationTests
{
    [Fact]
    public void FlattenUsesDepthFirstOrderAndDepth()
    {
        UiaTreeNode root = Node("root");
        UiaTreeNode first = Node("first");
        UiaTreeNode firstChild = Node("first-child");
        UiaTreeNode second = Node("second");
        first.Children.Add(firstChild);
        root.Children.Add(first);
        root.Children.Add(second);

        var flat = new List<(UiaTreeNode Node, int Depth)>();
        ElementOperations.Flatten(root, 0, flat, 100);

        Assert.Equal(
            new List<string> { "root", "first", "first-child", "second" },
            flat.Select(item => item.Node.Info.Name));
        Assert.Equal(new List<int> { 0, 1, 2, 1 }, flat.Select(item => item.Depth));
    }

    [Fact]
    public void FlattenRespectsLimit()
    {
        UiaTreeNode root = Node("root");

        for (int index = 0; index < 10; index++)
        {
            root.Children.Add(Node("child-" + index));
        }

        var flat = new List<(UiaTreeNode Node, int Depth)>();
        ElementOperations.Flatten(root, 0, flat, 4);

        Assert.Equal(4, flat.Count);
        Assert.Equal("child-2", flat[^1].Node.Info.Name);
    }

    private static UiaTreeNode Node(string name) => new()
    {
        Info = new UiaElementInfo(
            string.Empty, name, string.Empty, 50020, "Text",
            0, 0, 10, 10, true, false, 1, string.Empty),
    };
}
