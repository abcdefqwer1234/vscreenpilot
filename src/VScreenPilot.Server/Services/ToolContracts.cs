namespace VScreenPilot.Services;

/// <summary>应用启动请求；用 init 属性避免长参数构造。</summary>
internal sealed record AppLaunchRequest
{
    public string? Path { get; init; }
    public string? Window { get; init; }
    public string? Args { get; init; }
    public int WaitMs { get; init; } = 15000;
    public bool NewInstance { get; init; } = true;
    public bool EnsureDocument { get; init; } = true;
    public bool Place { get; init; } = true;
    public bool Maximize { get; init; } = true;
    public string OnNoWindow { get; init; } = "leave";
    public string Lifecycle { get; init; } = "session";
    public string Fit { get; init; } = "clamp";
    public int? Pid { get; init; }
    public long? Hwnd { get; init; }
    public bool PositionGuard { get; init; }
    public bool? CloseOnRelease { get; init; }
    public bool Takeover { get; init; }
    public bool AttachOnly { get; init; }
    public string? Ownership { get; init; }
    public string? ClosePolicy { get; init; }
    public int PositionGuardTtlMs { get; init; }
}

/// <summary>元素查找条件。</summary>
internal sealed record ElementQuery
{
    public string? Name { get; init; }
    public string? ControlType { get; init; }
    public string? AutomationId { get; init; }
    public string NameMatch { get; init; } = "exact";
    public int Index { get; init; }
    public bool All { get; init; }
    public int MaxResults { get; init; } = 20;
    public bool IncludeOffscreen { get; init; }
    public int? Pid { get; init; }
    public string? Role { get; init; }
    public string Prefer { get; init; } = "auto";
    public string? Within { get; init; }
    public bool NewSnapshot { get; init; }
    public string Scope { get; init; } = "app";
    public string RootStrategy { get; init; } = "auto";
    public string Backend { get; init; } = "auto";
    public string Freshness { get; init; } = "live";
    public bool Refresh { get; init; }
    public int QuietMs { get; init; } = 100;
    public bool IncludeValues { get; init; }
}

/// <summary>表格读取条件。</summary>
internal sealed record TableQuery
{
    public string? RootRef { get; init; }
    public string? Within { get; init; }
    public string? Name { get; init; }
    public string NameMatch { get; init; } = "exact";
    public string? ControlType { get; init; }
    public string? AutomationId { get; init; }
    public int? Pid { get; init; }
    public int Index { get; init; }
    public int MaxRows { get; init; } = 100;
    public int RowStart { get; init; }
    public bool IncludeHeader { get; init; } = true;
    public IReadOnlyList<string>? Columns { get; init; }
    public int MaxCells { get; init; } = 5000;
    public string Mode { get; init; } = "auto";
    public string Backend { get; init; } = "auto";
    public string Freshness { get; init; } = "live";
    public int QuietMs { get; init; } = 100;
    public bool AllowClipboard { get; init; }
    public string CopyMode { get; init; } = "row";
}

/// <summary>UI 树查询条件。</summary>
internal sealed record UiTreeQuery
{
    public int? MaxDepth { get; init; }
    public bool? InteractiveOnly { get; init; }
    public int? MaxNodes { get; init; }
    public string? Root { get; init; }
    public int? Pid { get; init; }
    public string? Format { get; init; }
    public bool NewSnapshot { get; init; }
    public int? TimeBudgetMs { get; init; }
    public string? Cursor { get; init; }
    public string RootStrategy { get; init; } = "auto";
}

/// <summary>read_element 查询条件。</summary>
internal sealed record ReadElementQuery
{
    public string Ref { get; init; } = string.Empty;
    public string Freshness { get; init; } = "live";
    public int QuietMs { get; init; } = 100;
    public string Backend { get; init; } = "auto";
    public bool AllowClipboard { get; init; }
    public int MaxChars { get; init; } = 65536;
    public int MsaaMaxDepth { get; init; } = 8;
}

/// <summary>read_property_grid 查询条件。</summary>
internal sealed record PropertyGridQuery
{
    public string? RootRef { get; init; }
    public string Mode { get; init; } = "auto";
    public int MaxRows { get; init; } = 200;
    public int RowStart { get; init; }
    public bool AllowClipboard { get; init; }
    public string CopyMode { get; init; } = "row";
    public bool IncludeTypes { get; init; } = true;
    public string Freshness { get; init; } = "live";
    public int QuietMs { get; init; } = 100;
    public string Reveal { get; init; } = "auto";
    public int? Pid { get; init; }
}

/// <summary>copy_text 查询条件。</summary>
internal sealed record CopyTextQuery
{
    public string? Ref { get; init; }
    public string? LabelRef { get; init; }
    public string? ValueRef { get; init; }
    public string CopyMode { get; init; } = "row";
    public bool SelectAll { get; init; }
    public int WaitMs { get; init; } = 1500;
    public bool RestoreClipboard { get; init; } = true;
    public bool AllowNonText { get; init; }
    public int? Pid { get; init; }
}

/// <summary>像素点击请求。</summary>
internal sealed record ClickRequest
{
    public int X { get; init; }
    public int Y { get; init; }
    public string Button { get; init; } = "left";
    public int Clicks { get; init; } = 1;
    public string Mode { get; init; } = "auto";
    public bool KeepForeground { get; init; }
    public bool Observe { get; init; } = true;
    public bool FallbackInput { get; init; }
    public bool ContextMenu { get; init; }
    public int IntervalMs { get; init; } = 50;
    public bool AllowDestructive { get; init; }
    public int SettleMs { get; init; }
    public bool AbortOnWindowChange { get; init; } = true;
}

/// <summary>OCR 点击请求。</summary>
internal sealed record ClickTextRequest
{
    public string Text { get; init; } = string.Empty;
    public bool KeepForeground { get; init; }
    public bool Observe { get; init; } = true;
    public string Channel { get; init; } = "auto";
    public bool RequireUnique { get; init; }
    public int? RegionX { get; init; }
    public int? RegionY { get; init; }
    public int? RegionWidth { get; init; }
    public int? RegionHeight { get; init; }
    public bool FallbackInput { get; init; }
    public bool AllowDestructive { get; init; }
    public int Upscale { get; init; }
    public bool OnOutOfBoundsClip { get; init; } = true;
}

/// <summary>屏幕 OCR 读取请求。</summary>
internal sealed record ScreenTextRequest
{
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? Query { get; init; }
    public int MaxLines { get; init; } = 50;
    public int Upscale { get; init; }
    public bool OnOutOfBoundsClip { get; init; } = true;
    public string Mode { get; init; } = "locate";
    public string? Lang { get; init; }
    public string Joiner { get; init; } = "space";
}

/// <summary>环境释放请求。</summary>
internal sealed record ReleaseRequest
{
    public bool KeepDisplay { get; init; } = true;
    public string OnDirty { get; init; } = "abort";
    public bool AllowDataLoss { get; init; }
    public string? ClosePolicy { get; init; }
}
