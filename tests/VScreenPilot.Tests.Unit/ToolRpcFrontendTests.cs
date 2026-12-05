using System.Text.Json;
using VScreenPilot.Mcp;
using VScreenPilot.Tools;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class ToolRpcFrontendTests
{
    [Fact]
    public void SchemaCatalogMatchesFullCatalogWithoutHandlers()
    {
        ToolRegistry schemas = ToolCatalog.LoadSchemas();
        ToolRegistry full = ToolHandlerMap.Build(null!, null, null);

        Assert.Equal(full.Count, schemas.Count);
        Assert.Equal(
            full.All.Select(tool => tool.Name).OrderBy(name => name, StringComparer.Ordinal),
            schemas.All.Select(tool => tool.Name).OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public void ReadOnlyBatchAllowsOnlyReadSteps()
    {
        ToolRegistry schemas = ToolCatalog.LoadSchemas();
        ToolDescriptor runActions = schemas.All.Single(tool => tool.Name == "run_actions");

        JsonElement readOnlyBatch = JsonDocument.Parse("""
            {"steps":[
              {"action":"read_property_grid","args":{"root_ref":"e1","reveal":"never"}},
              {"action":"select_element","args":{"ref":"e1"}},
              {"action":"read_element","args":{"ref":"e1"}}
            ]}
            """).RootElement;

        JsonElement revealBatch = JsonDocument.Parse("""
            {"steps":[{"action":"read_property_grid","args":{"root_ref":"e1"}}]}
            """).RootElement;

        JsonElement writeBatch = JsonDocument.Parse("""
            {"steps":[{"action":"click","args":{"x":1,"y":1}}]}
            """).RootElement;

        Assert.True(ToolReadOnlyPolicy.Allows(runActions, readOnlyBatch, schemas));
        Assert.False(ToolReadOnlyPolicy.Allows(runActions, revealBatch, schemas));
        Assert.False(ToolReadOnlyPolicy.Allows(runActions, writeBatch, schemas));
    }

    [Fact]
    public void ReadOnlyNormalizationDefaultsPropertyGridRevealToNever()
    {
        ToolRegistry schemas = ToolCatalog.LoadSchemas();
        ToolDescriptor grid = schemas.All.Single(tool => tool.Name == "read_property_grid");
        JsonElement arguments = JsonDocument.Parse("""{"root_ref":"e1"}""").RootElement;

        JsonElement normalized = ToolReadOnlyPolicy.NormalizeForReadOnly(grid, arguments);

        Assert.Equal("never", normalized.GetProperty("reveal").GetString());
        Assert.True(ToolReadOnlyPolicy.Allows(grid, normalized, schemas));
    }

    [Fact]
    public void InvokeSelectPatternIsAllowedButInvokeIsNot()
    {
        ToolRegistry schemas = ToolCatalog.LoadSchemas();
        ToolDescriptor invoke = schemas.All.Single(tool => tool.Name == "invoke_element");

        JsonElement select = JsonDocument.Parse("""{"ref":"e1","pattern":"select"}""").RootElement;
        JsonElement write = JsonDocument.Parse("""{"ref":"e1","pattern":"invoke"}""").RootElement;

        Assert.True(ToolReadOnlyPolicy.Allows(invoke, select, schemas));
        Assert.False(ToolReadOnlyPolicy.Allows(invoke, write, schemas));
    }
}
