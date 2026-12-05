using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Errors;
using VScreenPilot.Services;
using VScreenPilot.Tools;
using VScreenPilot.Views;
using static VScreenPilot.Json.JsonArgReader;

namespace VScreenPilot.Mcp;

/// <summary>Element 组：find_element / get_ui_tree / invoke_element / set_element_value / get_element_text。</summary>
internal sealed class ElementTools
{
    private static readonly string[] UnsupportedLabelValueArgs =
    {
        "name", "control_type", "automation_id", "index",
        "columns", "max_cells", "include_header",
    };

    private static readonly string[] LabelValueColumns =
    {
        "name", "value", "raw", "source", "readable",
    };

    private readonly IElementService _elements;

    public ElementTools(IElementService elements) => _elements = elements;

    public ToolResponse FindElement(JsonElement arguments)
    {
        string? controlType = OptionalString(arguments, "control_type");
        if (controlType is not null && !VScreenPilot.Uia.UiaService.IsKnownControlType(controlType))
        {
            var supported = new JsonArray();

            foreach (string item in VScreenPilot.Uia.UiaService.SupportedControlTypes)
            {
                supported.Add(item);
            }

            throw new ToolException(
                "E_INVALID_ARG",
                $"control_type 无效: {controlType}",
                new JsonObject { ["field"] = "control_type", ["supported"] = supported },
                retryable: false,
                hint: "使用 UIA 控件类型英文名，例如 Button、Edit、Document",
                stage: "validate");
        }

        return ToolResponseWriter.FromView(_elements.Find(new ElementQuery
        {
            Name = OptionalString(arguments, "name"),
            ControlType = controlType,
            AutomationId = OptionalString(arguments, "automation_id"),
            NameMatch = OptionalString(arguments, "name_match") ?? "exact",
            Index = OptionalInt(arguments, "index", 0),
            All = OptionalBool(arguments, "all", false),
            MaxResults = OptionalInt(arguments, "max_results", 20),
            IncludeOffscreen = OptionalBool(arguments, "include_offscreen", false),
            Pid = OptionalNullableInt(arguments, "pid"),
            Role = OptionalString(arguments, "role"),
            Prefer = OptionalString(arguments, "prefer") ?? "auto",
            Within = OptionalString(arguments, "within"),
            NewSnapshot = OptionalBool(arguments, "new_snapshot", false),
            Scope = OptionalString(arguments, "scope") ?? "app",
            RootStrategy = OptionalString(arguments, "root_strategy") ?? "auto",
            Backend = OptionalString(arguments, "backend") ?? "auto",
            Freshness = OptionalString(arguments, "freshness") ?? "live",
            Refresh = OptionalBool(arguments, "refresh", false),
            QuietMs = OptionalInt(arguments, "quiet_ms", 100),
            IncludeValues = OptionalBool(arguments, "include_values", false),
        }));
    }

    public ToolResponse ReadTable(JsonElement arguments)
    {
        string mode = OptionalString(arguments, "mode") ?? "auto";

        if (string.Equals(mode, "label_value", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string name in UnsupportedLabelValueArgs)
            {
                if (arguments.TryGetProperty(name, out _))
                {
                    throw new ToolException(
                        "E_INVALID_ARG",
                        $"read_table(mode=label_value) 不消费 {name}；请改用 read_property_grid 或删除该参数",
                        new JsonObject { ["field"] = name, ["mode"] = mode });
                }
            }

            PropertyGridView grid = _elements.ReadPropertyGrid(new PropertyGridQuery
            {
                RootRef = OptionalString(arguments, "root_ref") ?? OptionalString(arguments, "within"),
                Mode = OptionalString(arguments, "backend") ?? "auto",
                MaxRows = OptionalInt(arguments, "max_rows", 200),
                RowStart = OptionalInt(arguments, "row_start", 0),
                AllowClipboard = OptionalBool(arguments, "allow_clipboard", false),
                CopyMode = OptionalString(arguments, "copy_mode") ?? "row",
                Freshness = OptionalString(arguments, "freshness") ?? "live",
                QuietMs = OptionalInt(arguments, "quiet_ms", 100),
                Reveal = "never",
                IncludeTypes = true,
                Pid = OptionalNullableInt(arguments, "pid"),
            });
            return ToolResponseWriter.FromView(ToTableView(grid));
        }

        string backend = OptionalString(arguments, "backend") ?? "auto";
        string freshness = OptionalString(arguments, "freshness") ?? "live";
        bool allowClipboard = OptionalBool(arguments, "allow_clipboard", false);
        string copyMode = OptionalString(arguments, "copy_mode") ?? "row";
        int quietMs = OptionalInt(arguments, "quiet_ms", 100);

        if (!string.Equals(backend, "auto", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(freshness, "live", StringComparison.OrdinalIgnoreCase) ||
            allowClipboard ||
            !string.Equals(copyMode, "row", StringComparison.OrdinalIgnoreCase) ||
            quietMs != 100)
        {
            throw new ToolException(
                "E_INVALID_ARG",
                "read_table(mode=auto) 不消费 backend/freshness/allow_clipboard/copy_mode/quiet_ms；请改用 read_property_grid",
                new JsonObject
                {
                    ["backend"] = backend,
                    ["freshness"] = freshness,
                    ["allow_clipboard"] = allowClipboard,
                    ["copy_mode"] = copyMode,
                    ["quiet_ms"] = quietMs,
                });
        }

        IReadOnlyList<string>? columns = null;

        if (arguments.TryGetProperty("columns", out JsonElement columnsElement))
        {
            if (columnsElement.ValueKind != JsonValueKind.Array)
            {
                throw new ToolException("E_INVALID_ARG", "columns 必须是字符串数组");
            }

            var values = new List<string>();

            foreach (JsonElement item in columnsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new ToolException("E_INVALID_ARG", "columns 必须是字符串数组");
                }

                values.Add(item.GetString() ?? string.Empty);
            }

            columns = values;
        }

        return ToolResponseWriter.FromView(_elements.ReadTable(new TableQuery
        {
            RootRef = OptionalString(arguments, "root_ref"),
            Within = OptionalString(arguments, "within"),
            Name = OptionalString(arguments, "name"),
            NameMatch = OptionalString(arguments, "name_match") ?? "exact",
            ControlType = OptionalString(arguments, "control_type"),
            AutomationId = OptionalString(arguments, "automation_id"),
            Pid = OptionalNullableInt(arguments, "pid"),
            Index = OptionalInt(arguments, "index", 0),
            MaxRows = OptionalInt(arguments, "max_rows", 100),
            RowStart = OptionalInt(arguments, "row_start", 0),
            IncludeHeader = OptionalBool(arguments, "include_header", true),
            Columns = columns,
            MaxCells = OptionalInt(arguments, "max_cells", 5000),
            Mode = mode,
            Backend = OptionalString(arguments, "backend") ?? "auto",
            Freshness = OptionalString(arguments, "freshness") ?? "live",
            QuietMs = OptionalInt(arguments, "quiet_ms", 100),
            AllowClipboard = OptionalBool(arguments, "allow_clipboard", false),
            CopyMode = OptionalString(arguments, "copy_mode") ?? "row",
        }));
    }

    private static TableView ToTableView(PropertyGridView grid)
    {
        var rows = new List<IReadOnlyDictionary<string, string>>(grid.Rows.Count);

        foreach (PropertyGridRowView row in grid.Rows)
        {
            rows.Add(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["_row"] = row.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["name"] = row.Name,
                ["value"] = row.Value ?? string.Empty,
                ["raw"] = row.Raw ?? string.Empty,
                ["source"] = row.Source,
                ["readable"] = row.Readable ? "true" : "false",
            });
        }

        return new TableView(
            grid.Ref,
            grid.Name,
            "LabelValue",
            grid.Source,
            LabelValueColumns,
            rows,
            grid.RowCount,
            5,
            grid.Truncated,
            grid.SnapshotId);
    }

    public ToolResponse ReadPropertyGrid(JsonElement arguments)
    {
        string reveal = OptionalString(arguments, "reveal") ?? "auto";

        if (reveal is not ("auto" or "never"))
        {
            throw new ToolException(
                "E_INVALID_ARG",
                $"reveal 必须是 auto 或 never（收到 {reveal}）",
                new JsonObject { ["field"] = "reveal", ["value"] = reveal },
                retryable: false,
                hint: "需要逐行选中读取值时用 reveal=auto；只读会话用 reveal=never",
                stage: "validate");
        }

        return ToolResponseWriter.FromView(_elements.ReadPropertyGrid(new PropertyGridQuery
        {
            RootRef = OptionalString(arguments, "root_ref"),
            Mode = OptionalString(arguments, "mode") ?? "auto",
            MaxRows = OptionalInt(arguments, "max_rows", 200),
            RowStart = OptionalInt(arguments, "row_start", 0),
            AllowClipboard = OptionalBool(arguments, "allow_clipboard", false),
            CopyMode = OptionalString(arguments, "copy_mode") ?? "row",
            IncludeTypes = OptionalBool(arguments, "include_types", true),
            Freshness = OptionalString(arguments, "freshness") ?? "live",
            QuietMs = OptionalInt(arguments, "quiet_ms", 100),
            Reveal = reveal,
            Pid = OptionalNullableInt(arguments, "pid"),
        }));
    }

    public ToolResponse GetUiTree(JsonElement arguments) =>
        ToolResponseWriter.FromView(_elements.GetUiTree(new UiTreeQuery
        {
            MaxDepth = OptionalNullableInt(arguments, "max_depth"),
            InteractiveOnly = OptionalNullableBool(arguments, "interactive_only"),
            MaxNodes = OptionalNullableInt(arguments, "max_nodes"),
            Root = OptionalString(arguments, "root"),
            Pid = OptionalNullableInt(arguments, "pid"),
            Format = OptionalString(arguments, "format"),
            NewSnapshot = OptionalBool(arguments, "new_snapshot", false),
            TimeBudgetMs = OptionalNullableInt(arguments, "time_budget_ms"),
            Cursor = OptionalString(arguments, "cursor"),
            RootStrategy = OptionalString(arguments, "root_strategy") ?? "auto",
        }));

    public ToolResponse InvokeElement(JsonElement arguments)
    {
        string reference = OptionalString(arguments, "ref")
            ?? throw new ToolException("E_INVALID_ARG", "invoke_element 需要 ref");
        bool allowClick = OptionalBool(arguments, "allow_click", false);
        bool allowDestructive = OptionalBool(arguments, "allow_destructive", false);
        string? pattern = OptionalString(arguments, "pattern");
        string? selectText = OptionalString(arguments, "select_text");

        return ToolResponseWriter.FromView(
            _elements.Invoke(reference, allowClick, pattern, selectText, allowDestructive));
    }

    public ToolResponse SetElementValue(JsonElement arguments)
    {
        string reference = OptionalString(arguments, "ref")
            ?? throw new ToolException("E_INVALID_ARG", "set_element_value 需要 ref");
        string value = OptionalString(arguments, "value")
            ?? throw new ToolException("E_INVALID_ARG", "set_element_value 需要 value");

        return ToolResponseWriter.FromView(_elements.SetValue(
            reference,
            value,
            OptionalBool(arguments, "allow_keyboard", false),
            OptionalString(arguments, "mode"),
            OptionalBool(arguments, "allow_destructive", false),
            OptionalBool(arguments, "strict_verify", false)));
    }

    public ToolResponse GetElementText(JsonElement arguments)
    {
        string reference = OptionalString(arguments, "ref")
            ?? throw new ToolException("E_INVALID_ARG", "get_element_text 需要 ref");
        int maxChars = OptionalInt(arguments, "max_chars", 4096);

        return ToolResponseWriter.FromView(_elements.GetText(
            reference, maxChars, OptionalBool(arguments, "allow_clipboard", false)));
    }

    public ToolResponse ReadElement(JsonElement arguments)
    {
        string reference = OptionalString(arguments, "ref")
            ?? throw new ToolException("E_INVALID_ARG", "read_element 需要 ref");

        return ToolResponseWriter.FromView(_elements.ReadElement(new ReadElementQuery
        {
            Ref = reference,
            Freshness = OptionalString(arguments, "freshness") ?? "live",
            QuietMs = OptionalInt(arguments, "quiet_ms", 100),
            Backend = OptionalString(arguments, "backend") ?? "auto",
            AllowClipboard = OptionalBool(arguments, "allow_clipboard", false),
            MaxChars = OptionalInt(arguments, "max_chars", 65536),
            MsaaMaxDepth = OptionalInt(arguments, "msaa_max_depth", 8),
        }));
    }

    public ToolResponse RefreshElement(JsonElement arguments)
    {
        string reference = OptionalString(arguments, "ref")
            ?? throw new ToolException("E_INVALID_ARG", "refresh_element 需要 ref");

        return ToolResponseWriter.FromView(_elements.RefreshElement(reference));
    }

    public ToolResponse SelectElement(JsonElement arguments)
    {
        string reference = OptionalString(arguments, "ref")
            ?? throw new ToolException("E_INVALID_ARG", "select_element 需要 ref");

        return ToolResponseWriter.FromView(_elements.SelectElement(
            reference,
            OptionalString(arguments, "pattern") ?? "select",
            OptionalBool(arguments, "allow_destructive", false)));
    }

    public ToolResponse ExpandElement(JsonElement arguments)
    {
        string reference = OptionalString(arguments, "ref")
            ?? throw new ToolException("E_INVALID_ARG", "expand_element 需要 ref");

        return ToolResponseWriter.FromView(_elements.ExpandElement(reference));
    }

    public ToolResponse EnsureOnDisplay(JsonElement arguments) =>
        ToolResponseWriter.FromView(_elements.EnsureOnDisplay(
            OptionalString(arguments, "ref"),
            OptionalNullableLong(arguments, "hwnd"),
            OptionalNullableInt(arguments, "pid"),
            OptionalBool(arguments, "move", true),
            OptionalBool(arguments, "guard", false),
            OptionalString(arguments, "mode"),
            OptionalInt(arguments, "guard_ttl_ms", 0)));

    public ToolResponse SelectTab(JsonElement arguments)
    {
        string name = OptionalString(arguments, "name")
            ?? throw new ToolException("E_INVALID_ARG", "select_tab 需要 name");

        return ToolResponseWriter.FromView(_elements.SelectTab(
            name,
            OptionalString(arguments, "name_match") ?? "exact",
            OptionalInt(arguments, "index", 0),
            OptionalNullableInt(arguments, "pid")));
    }

    public ToolResponse CloseTab(JsonElement arguments)
    {
        string name = OptionalString(arguments, "name")
            ?? throw new ToolException("E_INVALID_ARG", "close_tab 需要 name");

        return ToolResponseWriter.FromView(_elements.CloseTab(
            name,
            OptionalString(arguments, "name_match") ?? "exact",
            OptionalInt(arguments, "index", 0),
            OptionalNullableInt(arguments, "pid"),
            OptionalBool(arguments, "allow_destructive", false)));
    }
}
