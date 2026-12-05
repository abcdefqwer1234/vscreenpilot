using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Interop.UIAutomationClient;
using VScreenPilot.Interop;

namespace VScreenPilot.Uia;

/// <summary>UI 树构建请求。</summary>
internal sealed record UiTreeRequest(
    IntPtr Hwnd,
    string? RootRuntimeId,
    int MaxDepth,
    bool InteractiveOnly,
    int MaxNodes,
    int TimeBudgetMs);

/// <summary>Tree：UiaService 的拆分子集。</summary>
internal sealed class UiaTreeOps
{
    private readonly UiaService _core;

    public UiaTreeOps(UiaService core) => _core = core;
    public UiaTreeResult BuildTree(UiTreeRequest request, Func<bool>? isCancelled)
    {
        // 树构建同样访问 IUIAutomation；必须与 find/invoke 串行，否则会跨线程使用 COM 对象。
        lock (_core._sync)
        {
            return BuildTreeCore(request, isCancelled);
        }
    }

    internal UiaTreeResult BuildTreeCore(UiTreeRequest request, Func<bool>? isCancelled)
    {
        IntPtr hwnd = request.Hwnd;
        string? rootRuntimeId = request.RootRuntimeId;
        int maxDepth = request.MaxDepth;
        bool interactiveOnly = request.InteractiveOnly;
        int maxNodes = request.MaxNodes;
        int timeBudgetMs = request.TimeBudgetMs;

        IUIAutomationElement? rootElement = null;
        UiaElementHandle? rootHandle = null;
        var stopwatch = Stopwatch.StartNew();
        int depthLimit = Math.Clamp(maxDepth, 1, 10);
        int nodeLimit = Math.Clamp(maxNodes, 1, 1024);

        try
        {
            rootElement = AcquireRoot(hwnd, rootRuntimeId, out rootHandle);

            if (rootElement is null)
            {
                return new UiaTreeResult(null, 0, 0, 0, false, "root_not_found", 0, 0);
            }

            UiaElementInfo? rootInfo = _core.Factory.Describe(rootElement, cached: true);

            if (rootInfo is null)
            {
                return new UiaTreeResult(null, 0, 0, 0, false, "root_unavailable", 0, 0);
            }

            TreeBuildState state = CreateTreeState(
                depthLimit, nodeLimit, interactiveOnly, timeBudgetMs, stopwatch, isCancelled);

            var root = new UiaTreeNode { Info = rootInfo };
            BuildChildren(rootElement, root, 1, state);

            return new UiaTreeResult(
                root,
                state.Nodes,
                state.Visited,
                state.Pruned,
                state.Truncated,
                state.Reason,
                state.MaxDepthReached,
                Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2));
        }
        catch (COMException)
        {
            return new UiaTreeResult(
                null, 0, 0, 0, false, "uia_error", 0,
                Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2));
        }
        finally
        {
            rootHandle?.Dispose();

            if (rootHandle is null)
            {
                UiaElementFactoryOps.ReleaseElement(rootElement);
            }
        }
    }

    private IUIAutomationElement? AcquireRoot(
        IntPtr hwnd, string? rootRuntimeId, out UiaElementHandle? rootHandle)
    {
        if (!string.IsNullOrWhiteSpace(rootRuntimeId))
        {
            rootHandle = _core.LocateOps.FindByRuntimeId(hwnd, rootRuntimeId);

            // 句柄负责释放；这里用同一对象继续查询。
            return rootHandle?.Element;
        }

        rootHandle = null;

        // 必须使用 BuildCache 版本，否则后续读取 Cached* 属性会抛 ArgumentException。
        return hwnd != IntPtr.Zero
            ? _core._automation.ElementFromHandleBuildCache(
                _core.FindOps.ResolveUwpContentHwnd(hwnd), _core._elementCache)
            : _core._automation.GetRootElementBuildCache(_core._elementCache);
    }

    private static TreeBuildState CreateTreeState(
        int maxDepth,
        int maxNodes,
        bool interactiveOnly,
        int timeBudgetMs,
        Stopwatch stopwatch,
        Func<bool>? isCancelled) =>
        new()
        {
            MaxDepth = maxDepth,
            MaxNodes = maxNodes,
            InteractiveOnly = interactiveOnly,
            Deadline = timeBudgetMs,
            Stopwatch = stopwatch,
            VisitedLimit = Math.Max(64, maxNodes * 6),
            IsCancelled = isCancelled,
            Nodes = 1,
        };

    private bool HasChildren(IUIAutomationElement element)
    {
        IUIAutomationElementArray? children = null;

        try
        {
            children = element.FindAllBuildCache(
                TreeScope.TreeScope_Children, _core.TrueCondition, _core._elementCache);
            return children is not null && children.Length > 0;
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            UiaElementFactoryOps.ReleaseElement(children);
        }
    }

    internal void BuildChildren(
        IUIAutomationElement element, UiaTreeNode node, int depth, TreeBuildState state)
    {
        if (depth > state.MaxDepth)
        {
            if (HasChildren(element))
            {
                state.Truncate("max_depth");
            }

            return;
        }

        if (state.IsCancelled?.Invoke() == true)
        {
            state.Truncate("cancelled");
            return;
        }

        if (state.Stopwatch.ElapsedMilliseconds > state.Deadline)
        {
            state.Truncate("time_budget");
            return;
        }

        IUIAutomationElementArray? children = null;

        try
        {
            children = element.FindAllBuildCache(
                TreeScope.TreeScope_Children, _core.TrueCondition, _core._elementCache);
        }
        catch (COMException)
        {
            return;
        }

        if (children is null)
        {
            return;
        }

        try
        {
            int count = children.Length;

            for (int i = 0; i < count; i++)
            {
                if (state.Nodes >= state.MaxNodes)
                {
                    state.Truncate("max_nodes");
                    return;
                }

                if (state.Visited >= state.VisitedLimit)
                {
                    state.Truncate("visited_limit");
                    return;
                }

                if ((i & 7) == 0)
                {
                    if (state.Stopwatch.ElapsedMilliseconds > state.Deadline)
                    {
                        state.Truncate("time_budget");
                        return;
                    }

                    if (state.IsCancelled?.Invoke() == true)
                    {
                        state.Truncate("cancelled");
                        return;
                    }
                }

                VisitChild(children, i, node, depth, state);
            }
        }
        finally
        {
            UiaElementFactoryOps.ReleaseElement(children);
        }
    }

    internal void VisitChild(
        IUIAutomationElementArray children, int i, UiaTreeNode node, int depth, TreeBuildState state)
    {
        IUIAutomationElement? child = null;

        try
        {
            child = children.GetElement(i);
            if (child is null)
            {
                return;
            }

            state.Visited++;
            state.MaxDepthReached = Math.Max(state.MaxDepthReached, depth);

            UiaElementInfo? info = _core.Factory.Describe(child, cached: true);
            if (info is null)
            {
                return;
            }

            if (IsNoiseControl(info.ControlType))
            {
                // 滚动条/进度条/分隔条内部全是机械按钮，进树只会污染上下文。
                return;
            }

            var childNode = new UiaTreeNode { Info = info };

            if (depth < state.MaxDepth)
            {
                BuildChildren(child, childNode, depth + 1, state);
            }
            else if (HasChildren(child))
            {
                // 叶子节点不算截断；只有确实还有更深子节点时才标记 max_depth。
                state.Truncate("max_depth");
            }

            if (state.InteractiveOnly && !IsInteresting(childNode))
            {
                state.Pruned++;

                // 单子节点的无意义容器（Chromium 常见）直接上提，别让它吃掉深度预算。
                if (childNode.Children.Count == 1)
                {
                    node.Children.Add(childNode.Children[0]);
                }

                return;
            }

            // 递归可能已经用满预算；此时不能再把当前节点计入，否则 max_nodes 会被超过。
            if (state.Nodes >= state.MaxNodes)
            {
                state.Truncate("max_nodes");
                return;
            }

            state.Nodes++;
            node.Children.Add(childNode);
        }
        finally
        {
            UiaElementFactoryOps.ReleaseElement(child);
        }
    }

    internal bool IsInteresting(UiaTreeNode node) =>
        node.Children.Count > 0 ||
        node.Info.Focusable ||
        node.Info.Focused ||
        UiaService.InteractiveControlTypes.Contains(node.Info.ControlType) ||
        // 画布/自绘应用常把内容暴露成无子节点、不可聚焦的 Text/Image/Custom。
        // 名字为空时再看 Value/Text：很多文本控件只有 TextPattern 内容。
        (node.Info.ControlType is 50020 or 50006 or 50025 &&
         (!string.IsNullOrWhiteSpace(node.Info.Name) ||
          !string.IsNullOrWhiteSpace(node.Info.Value) ||
          !string.IsNullOrWhiteSpace(node.Info.Text)));

    internal bool IsNoiseControl(int controlType) =>
        controlType is 50012 or 50014 or 50027 or 50038; // ProgressBar/ScrollBar/Thumb/Separator

    internal sealed class TreeBuildState
    {
        public int MaxDepth;
        public int MaxNodes;
        public bool InteractiveOnly;
        public int Deadline;
        public Stopwatch Stopwatch = null!;
        public int VisitedLimit;
        public Func<bool>? IsCancelled;
        public int Nodes;
        public int Visited;
        public int Pruned;
        public int MaxDepthReached;
        public bool Truncated;
        public string? Reason;

        public void Truncate(string reason)
        {
            if (Truncated)
            {
                return;
            }

            Truncated = true;
            Reason = reason;
        }
    }

    /* ------------------------------------------------------------------ */
    /* 条件与元数据                                                        */
    /* ------------------------------------------------------------------ */
}
