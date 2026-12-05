using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Apps;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Ui;
using VScreenPilot.Uia;
using VScreenPilot.Views;
using VScreenPilot.Platform.Windows;
using VScreenPilot.Errors;
using VScreenPilot.Json;

namespace VScreenPilot.Session;

/// <summary>click_ref 的 UIA/MSAA 语义通道；从 InputClickOps 拆出。</summary>
internal sealed class InputClickRefOps
{
    internal readonly InputRouter _host;

    public InputClickRefOps(InputRouter host) => _host = host;

    public ClickRefView ClickElementRef(
        string reference, string? channel, bool keepForeground, bool fallbackInput = false,
        bool allowDestructive = false, string? at = null, bool selectOnly = false,
        int maxAttempts = 2)
    {
        // 只有显式传 at 才尊重 center；默认命中点对属性行/列表行会优先 label，
        // 避免点在两列网格的分隔线上导致“点击成功但没有选中”。
        bool atExplicit = !string.IsNullOrWhiteSpace(at);
        string atMode = NormalizeAt(at);
        ValidateMaxAttempts(maxAttempts);

        DisplayInfo display = _host._display.EnsureDisplay();
        ElementRefEntry probe = _host._element.RequireElement(reference);
        string mode = NormalizeChannel(channel);

        // MSAA 控件没有 UIA 句柄：显式 channel 仍要遵守，不能一律走默认动作。
        if (MsaaService.TryParse(probe.RuntimeId, out IntPtr msaaHwnd, out int msaaOrdinal))
        {
            return ClickMsaaRef(
                probe, msaaHwnd, msaaOrdinal, mode, keepForeground, fallbackInput,
                allowDestructive, atMode, atExplicit, selectOnly, maxAttempts);
        }

        using UiaElementHandle handle = _host._element.ResolveHandle(
            reference, display, out ElementRefEntry entry, out bool refreshed);

        UiaElementInfo info = handle.Info;
        (int centerX, int centerY) = Center(info);

        if (selectOnly)
        {
            return SelectOnlyRef(handle, entry, refreshed, info, atMode, centerX, centerY);
        }

        HitElementView? hitView = DestructiveTargetGuard.Check(
            info, centerX, centerY, allowDestructive, "click_ref");

        if (mode is "auto" or "uia")
        {
            ClickRefView? invoked = TryInvokeRef(
                handle, mode, entry, refreshed, info, hitView, atMode, centerX, centerY);

            if (invoked is not null)
            {
                return invoked;
            }
        }

        // 显式 message/input 保持原语义；auto 才允许继续降级（含 fallback_input）。
        string coordinateMode = mode is "input" or "message" ? mode : "auto";
        return ClickWithVerification(
            handle, entry, info, coordinateMode, keepForeground, fallbackInput, allowDestructive,
            atMode, atExplicit, maxAttempts, refreshed);
    }

    private static string NormalizeChannel(string? channel)
    {
        string mode = (channel ?? "auto").Trim().ToLowerInvariant();

        if (mode is "auto" or "uia" or "message" or "input")
        {
            return mode;
        }

        throw new ToolException("E_INVALID_ARG", $"未知 click_ref channel: {mode}");
    }

    private static string NormalizeAt(string? at)
    {
        string mode = (at ?? "center").Trim().ToLowerInvariant();

        if (mode is "center" or "label" or "value")
        {
            return mode;
        }

        throw new ToolException("E_INVALID_ARG", $"未知 click_ref at: {mode}（可选 center/label/value）");
    }

    private static void ValidateMaxAttempts(int maxAttempts)
    {
        if (maxAttempts is < 1 or > 3)
        {
            throw new ToolException("E_INVALID_ARG", "max_attempts 必须在 1..3 之间");
        }
    }

    private ClickRefView SelectOnlyRef(
        UiaElementHandle handle, ElementRefEntry entry, bool refreshed, UiaElementInfo info,
        string atMode, int centerX, int centerY)
    {
        (bool selected, string? strategy) = handle.Invoke(UiaInvokePattern.Select);
        string? method = selected ? strategy ?? "SelectionItem" : null;

        if (!selected)
        {
            try
            {
                handle.Focus();
                selected = true;
                method = "focus";
            }
            catch (Exception)
            {
                // SetFocus 失败时统一报 E_PATTERN_UNSUPPORTED，不降级为坐标点击。
            }
        }

        if (!selected)
        {
            throw new ToolException(
                "E_PATTERN_UNSUPPORTED",
                "select_only 需要 SelectionItem.Select 或 Focus，当前控件两者都不可用",
                new JsonObject { ["ref"] = entry.Ref },
                retryable: false,
                hint: "去掉 select_only 后改用 channel=message/input，或对支持 SelectionItem 的节点调用",
                stage: "uia");
        }

        var attempts = new List<ClickAttemptView>
        {
            new(centerX, centerY, atMode, method, DestructiveTargetGuard.Describe(info), true),
        };

        return new ClickRefView(
            Clicked: true,
            Ref: entry.Ref,
            Channel: "uia",
            X: null,
            Y: null,
            Button: null,
            Clicks: null,
            Mode: null,
            Method: method,
            Pattern: method,
            InjectMs: null,
            DurationMs: null,
            Verified: null,
            KeepForeground: null,
            Refreshed: refreshed,
            Observed: ObserveAfterAction(entry),
            Bounds: new OptionalBoundsView(info.Left, info.Top, info.Width, info.Height),
            Detail: null,
            Hint: null,
            HitElement: DestructiveTargetGuard.Describe(info),
            SuspectNoop: false,
            Attempts: attempts,
            HitMatch: true,
            HitSource: "uia");
    }

    private ClickRefView? TryInvokeRef(
        UiaElementHandle handle, string mode, ElementRefEntry entry, bool refreshed,
        UiaElementInfo info, HitElementView? hitView, string atMode, int centerX, int centerY)
    {
        (bool invoked, string? strategy) = handle.Invoke(UiaInvokePattern.Auto);

        if (invoked)
        {
            var attempts = new List<ClickAttemptView>
            {
                new(centerX, centerY, atMode, strategy, hitView, true),
            };

            return new ClickRefView(
                Clicked: true,
                Ref: entry.Ref,
                Channel: "uia",
                X: null, Y: null, Button: null, Clicks: null, Mode: null, Method: null,
                Pattern: strategy,
                InjectMs: null, DurationMs: null, Verified: null, KeepForeground: null,
                Refreshed: refreshed,
                Observed: ObserveAfterAction(entry),
                Bounds: new OptionalBoundsView(info.Left, info.Top, info.Width, info.Height),
                Detail: null,
                Hint: null,
                HitElement: hitView,
                SuspectNoop: false,
                Attempts: attempts,
                HitMatch: true,
                HitSource: "uia");
        }

        if (mode != "uia")
        {
            return null;
        }

        throw new ToolException(
            "E_PATTERN_UNSUPPORTED",
            "该控件没有可用的 UIA Invoke/Toggle/Select 模式",
            new JsonObject { ["ref"] = entry.Ref },
            retryable: false,
            hint: "改用 channel=message 或 channel=input",
            stage: "uia");
    }

    private ClickRefView ClickWithVerification(
        UiaElementHandle handle, ElementRefEntry entry, UiaElementInfo info,
        string coordinateMode, bool keepForeground, bool fallbackInput, bool allowDestructive,
        string atMode, bool atExplicit, int maxAttempts, bool refreshed)
    {
        // 对属性行/列表行，默认点中心很容易落在标签/值分隔线上；未显式指定 at 时优先 label。
        string effectiveAt = !atExplicit && PreferLabel(info) ? "label" : atMode;
        string[] order = AttemptOrder(effectiveAt);
        int count = Math.Min(maxAttempts, order.Length);
        var attempts = new List<ClickAttemptView>();
        ClickView? lastClick = null;
        HitElementView? lastHit = null;
        string? lastSource = null;
        bool? lastMatch = null;

        for (int index = 0; index < count; index++)
        {
            // 上一次点击可能滚动/展开网格；每次尝试前刷新几何，避免继续按旧坐标点击。
            if (handle.RefreshInfo())
            {
                info = handle.Info;
            }

            string at = order[index];
            (int x, int y) = PointFor(info, at);
            ClickView click = _host.ClickOps.Click(new SessionClickRequest(
                x, y, "left", 1, coordinateMode,
                KeepForeground: keepForeground, Observe: true, FallbackInput: fallbackInput,
                AllowDestructive: allowDestructive));

            // 命中判定以“点击前”的元素为准：点击后 UI 可能新建编辑框/切换选中行，
            // 用点击后的元素比对会把成功点击误判成点错。
            HitElementView? preHit = click.HitElement;
            (UiaElementInfo? hitInfo, HitElementView? postHit, string source) =
                _host.ClickOps.ProbeHitAt(x, y, info.ProcessId);

            if (hitInfo is not null)
            {
                postHit = DestructiveTargetGuard.Check(
                    hitInfo, x, y, allowDestructive, "click_ref") ?? postHit;
            }

            bool? match = MatchTarget(preHit, info) ?? MatchTarget(postHit, info);
            HitElementView? reportHit = preHit ?? postHit;
            attempts.Add(new ClickAttemptView(x, y, at, click.Method, reportHit, match));
            lastClick = click;
            lastHit = reportHit;
            lastSource = source;
            lastMatch = match;

            if (match == true)
            {
                break;
            }
        }

        bool? suspectNoop = lastMatch is null
            ? null
            : lastMatch == false && lastClick?.Observed is { Changed: false };

        return BuildClickRef(
            entry, refreshed, lastClick!, attempts, lastMatch, lastSource, suspectNoop, lastHit);
    }

    internal static string[] AttemptOrder(string atMode) => atMode switch
    {
        "label" => ["label", "center", "value"],
        "value" => ["value", "center", "label"],
        _ => ["center", "value", "label"],
    };

    /// <summary>
    /// 宽而扁的 Custom/DataItem/ListItem/TreeItem 通常是“标签+值”整行，
    /// 点中心会落在列分隔线；未显式指定 at 时应优先点 label 区。
    /// </summary>
    internal static bool PreferLabel(UiaElementInfo info) =>
        (info.ControlTypeName is "Custom" or "DataItem" or "ListItem" or "TreeItem") &&
        info.Width >= Math.Max(1, info.Height) * 4;

    internal static bool PreferLabel(ElementRefEntry info) =>
        (info.ControlTypeName is "Custom" or "DataItem" or "ListItem" or "TreeItem") &&
        info.Right - info.Left >= Math.Max(1, info.Bottom - info.Top) * 4;

    private static (int X, int Y) Center(UiaElementInfo info) =>
        (info.Left + Math.Max(1, info.Width) / 2, info.Top + Math.Max(1, info.Height) / 2);

    internal static (int X, int Y) PointFor(UiaElementInfo info, string at)
    {
        int width = Math.Max(1, info.Width);
        int height = Math.Max(1, info.Height);
        int x = at switch
        {
            "label" => info.Left + Math.Max(1, width / 4),
            "value" => info.Left + Math.Max(1, width * 3 / 4),
            _ => info.Left + width / 2,
        };
        int y = info.Top + height / 2;

        return (
            Math.Clamp(x, info.Left, info.Left + Math.Max(0, width - 1)),
            Math.Clamp(y, info.Top, info.Top + Math.Max(0, height - 1)));
    }

    /// <summary>
    /// 命中判定：优先 runtime_id；没有时比较 name+control_type（要求几何重叠）；最后允许几何包含，
    /// 这样点击属性行内的标签/值单元格仍算命中该行。无法判断时返回 null，不把“未知”误报成“点错”。
    /// </summary>
    internal static bool? MatchTarget(HitElementView? hit, UiaElementInfo target)
    {
        if (hit is null)
        {
            return null;
        }

        if (RuntimeIdMatches(hit, target.RuntimeId))
        {
            return true;
        }

        bool hitValid = BoundsValid(hit.Bounds);
        bool targetValid = target.Width > 0 && target.Height > 0;
        bool nameType = NameTypeMatches(hit, target.Name, target.ControlTypeName);

        if (nameType && (!hitValid || !targetValid || Overlaps(hit.Bounds, target)))
        {
            return true;
        }

        if (hitValid && targetValid)
        {
            return Contains(hit.Bounds, target) || Contains(target, hit.Bounds);
        }

        return null;
    }

    private static bool? MatchTarget(HitElementView? hit, ElementRefEntry target)
    {
        if (hit is null)
        {
            return null;
        }

        if (RuntimeIdMatches(hit, target.RuntimeId))
        {
            return true;
        }

        bool hitValid = BoundsValid(hit.Bounds);
        bool targetValid = target.Right > target.Left && target.Bottom > target.Top;
        bool nameType = NameTypeMatches(hit, target.Name, target.ControlTypeName);

        if (nameType && (!hitValid || !targetValid || Overlaps(hit.Bounds, target)))
        {
            return true;
        }

        if (hitValid && targetValid)
        {
            return Contains(hit.Bounds, target) || Contains(target, hit.Bounds);
        }

        return null;
    }

    private static bool RuntimeIdMatches(HitElementView hit, string? targetRuntimeId) =>
        !string.IsNullOrEmpty(hit.RuntimeId) &&
        !string.IsNullOrEmpty(targetRuntimeId) &&
        string.Equals(hit.RuntimeId, targetRuntimeId, StringComparison.Ordinal);

    private static bool NameTypeMatches(HitElementView hit, string name, string controlType) =>
        !string.IsNullOrEmpty(hit.Name) &&
        string.Equals(hit.Name, name, StringComparison.Ordinal) &&
        string.Equals(hit.ControlType, controlType, StringComparison.OrdinalIgnoreCase);

    private static bool BoundsValid(BoundsView bounds) =>
        bounds.Width > 0 && bounds.Height > 0;

    private static bool Overlaps(BoundsView outer, UiaElementInfo inner) =>
        inner.Left < outer.X + outer.Width &&
        inner.Right > outer.X &&
        inner.Top < outer.Y + outer.Height &&
        inner.Bottom > outer.Y;

    private static bool Overlaps(BoundsView outer, ElementRefEntry inner) =>
        inner.Left < outer.X + outer.Width &&
        inner.Right > outer.X &&
        inner.Top < outer.Y + outer.Height &&
        inner.Bottom > outer.Y;

    private static bool Contains(BoundsView outer, UiaElementInfo inner) =>
        inner.Left >= outer.X &&
        inner.Top >= outer.Y &&
        inner.Right <= outer.X + outer.Width &&
        inner.Bottom <= outer.Y + outer.Height;

    private static bool Contains(BoundsView outer, ElementRefEntry inner) =>
        inner.Left >= outer.X &&
        inner.Top >= outer.Y &&
        inner.Right <= outer.X + outer.Width &&
        inner.Bottom <= outer.Y + outer.Height;

    private static bool Contains(UiaElementInfo outer, BoundsView inner) =>
        inner.X >= outer.Left &&
        inner.Y >= outer.Top &&
        inner.X + inner.Width <= outer.Right &&
        inner.Y + inner.Height <= outer.Bottom;

    private static bool Contains(ElementRefEntry outer, BoundsView inner) =>
        inner.X >= outer.Left &&
        inner.Y >= outer.Top &&
        inner.X + inner.Width <= outer.Right &&
        inner.Y + inner.Height <= outer.Bottom;

    private ClickRefView BuildClickRef(
        ElementRefEntry entry, bool refreshed, ClickView clickResult,
        IReadOnlyList<ClickAttemptView> attempts, bool? hitMatch, string? hitSource,
        bool? suspectNoop, HitElementView? hitElement) =>
        new(
            Clicked: true,
            Ref: entry.Ref,
            Channel: null,
            X: clickResult.X,
            Y: clickResult.Y,
            Button: clickResult.Button,
            Clicks: clickResult.Clicks,
            Mode: clickResult.Mode,
            Method: clickResult.Method,
            Pattern: null,
            InjectMs: clickResult.InjectMs,
            DurationMs: clickResult.DurationMs,
            Verified: clickResult.Verified,
            KeepForeground: clickResult.KeepForeground,
            Refreshed: refreshed,
            Observed: ObserveAfterAction(entry),
            Bounds: null,
            Detail: clickResult.Detail,
            Hint: clickResult.Hint,
            HitElement: hitElement ?? clickResult.HitElement,
            SuspectNoop: suspectNoop,
            Attempts: attempts,
            HitMatch: hitMatch,
            HitSource: hitSource is "uia" or "window" ? hitSource : null);

    /// <summary>
    /// 动作后的轻量观察：UIA 返回成功不代表应用真的响应了。
    /// 这里只报告控件是否还在/是否可用/是否获得焦点，失败不影响动作结果。
    /// </summary>
    internal ElementObservedView ObserveAfterAction(ElementRefEntry entry)
    {
        try
        {
            using UiaElementHandle? handle = string.IsNullOrEmpty(entry.RuntimeId)
                ? null
                : _host._uia.Uia.FindByRuntimeId(entry.Hwnd, entry.RuntimeId);

            if (handle is null)
            {
                return new ElementObservedView(false, null, null, null, null);
            }

            return new ElementObservedView(
                true,
                handle.Info.Enabled,
                handle.Info.Focused,
                handle.Info.Offscreen,
                null);
        }
        catch (Exception exception)
        {
            return new ElementObservedView(null, null, null, null, exception.Message);
        }
    }

    internal ClickRefView ClickMsaaRef(
        ElementRefEntry probe, IntPtr msaaHwnd, int msaaOrdinal, string mode,
        bool keepForeground, bool fallbackInput, bool allowDestructive,
        string atMode = "center", bool atExplicit = false, bool selectOnly = false,
        int maxAttempts = 2)
    {
        var bounds = _host._uia.Uia.InvokeMsaa(() => MsaaService.GetBounds(msaaHwnd, msaaOrdinal));

        if (selectOnly)
        {
            bool selected = _host._uia.Uia.InvokeMsaa(
                () => MsaaService.Select(msaaHwnd, msaaOrdinal, MsaaComOps.SelfLagTakeFocus));

            if (!selected)
            {
                throw new ToolException(
                    "E_PATTERN_UNSUPPORTED",
                    "MSAA 节点不支持 accSelect；select_only 不会降级为坐标点击",
                    new JsonObject { ["ref"] = probe.Ref },
                    retryable: false,
                    hint: "去掉 select_only 后改用 click_ref/click",
                    stage: "msaa");
            }

            int cx = bounds is null ? 0 : bounds.Value.Left + bounds.Value.Width / 2;
            int cy = bounds is null ? 0 : bounds.Value.Top + bounds.Value.Height / 2;
            var selectAttempts = new List<ClickAttemptView>
            {
                new(cx, cy, atMode, "accSelect", null, true),
            };

            return new ClickRefView(
                Clicked: true,
                Ref: probe.Ref,
                Channel: "msaa",
                X: null, Y: null, Button: null, Clicks: null, Mode: null, Method: "accSelect",
                Pattern: "accSelect",
                InjectMs: null, DurationMs: null, Verified: null, KeepForeground: null,
                Refreshed: false,
                Observed: new ElementObservedView(true, null, null, null, null),
                Bounds: bounds is null
                    ? new OptionalBoundsView(null, null, null, null)
                    : new OptionalBoundsView(
                        bounds.Value.Left, bounds.Value.Top, bounds.Value.Width, bounds.Value.Height),
                Detail: null, Hint: null,
                HitElement: null,
                SuspectNoop: false,
                Attempts: selectAttempts,
                HitMatch: true,
                HitSource: "msaa");
        }

        int centerX = bounds is null ? 0 : bounds.Value.Left + bounds.Value.Width / 2;
        int centerY = bounds is null ? 0 : bounds.Value.Top + bounds.Value.Height / 2;
        var probeInfo = new UiaElementInfo(
            probe.RuntimeId, probe.Name, probe.AutomationId, 0, probe.ControlTypeName,
            probe.Left, probe.Top, probe.Right, probe.Bottom, true, false, probe.Pid,
            string.Empty);
        HitElementView? hitView = DestructiveTargetGuard.Check(
            probeInfo, centerX, centerY, allowDestructive, "click_ref");

        bool acted = mode is "auto" or "uia" &&
                     _host._uia.Uia.InvokeMsaa(() => MsaaService.DoDefaultAction(msaaHwnd, msaaOrdinal));
        string resultChannel = acted ? "msaa" : string.Empty;

        if (acted)
        {
            var defaultAttempts = new List<ClickAttemptView>
            {
                new(centerX, centerY, atMode, "DoDefaultAction", hitView, true),
            };

            return new ClickRefView(
                Clicked: true,
                Ref: probe.Ref,
                Channel: resultChannel,
                X: null, Y: null, Button: null, Clicks: null, Mode: null, Method: null,
                Pattern: null, InjectMs: null, DurationMs: null, Verified: null,
                KeepForeground: null,
                Refreshed: false,
                Observed: new ElementObservedView(true, null, null, null, null),
                Bounds: bounds is null
                    ? new OptionalBoundsView(null, null, null, null)
                    : new OptionalBoundsView(
                        bounds.Value.Left, bounds.Value.Top, bounds.Value.Width, bounds.Value.Height),
                Detail: null, Hint: null,
                HitElement: hitView,
                SuspectNoop: false,
                Attempts: defaultAttempts,
                HitMatch: true,
                HitSource: "msaa");
        }

        if (mode != "uia" && bounds is not null)
        {
            // auto 在 MSAA 默认动作失败后允许继续走 UIA/消息/输入降级链。
            string msaaMode = mode switch
            {
                "input" => "input",
                "message" => "message",
                _ => "auto",
            };

            string effectiveAt = !atExplicit && PreferLabel(probe) ? "label" : atMode;
            string[] order = AttemptOrder(effectiveAt);
            int count = Math.Min(maxAttempts, order.Length);
            var attempts = new List<ClickAttemptView>();
            ClickView? lastClick = null;
            HitElementView? lastHit = null;
            string? lastSource = null;
            bool? lastMatch = null;

            for (int index = 0; index < count; index++)
            {
                // MSAA 元素可能因滚动/展开移动；每次尝试前重新取 bounds。
                var currentBounds = _host._uia.Uia.InvokeMsaa(
                    () => MsaaService.GetBounds(msaaHwnd, msaaOrdinal)) ?? bounds.Value;
                string at = order[index];
                (int x, int y) = MsaaPointFor(currentBounds, at);
                ClickView msaaClick = _host.ClickOps.Click(new SessionClickRequest(
                    x, y, "left", 1, msaaMode,
                    KeepForeground: keepForeground, Observe: true, FallbackInput: fallbackInput,
                    AllowDestructive: allowDestructive));

                HitElementView? preHit = msaaClick.HitElement;
                (UiaElementInfo? hitInfo, HitElementView? postHit, string source) =
                    _host.ClickOps.ProbeHitAt(x, y, probe.Pid);

                if (hitInfo is not null)
                {
                    postHit = DestructiveTargetGuard.Check(
                        hitInfo, x, y, allowDestructive, "click_ref") ?? postHit;
                }

                bool? match = MatchTarget(preHit, probe) ?? MatchTarget(postHit, probe);
                HitElementView? reportHit = preHit ?? postHit;
                attempts.Add(new ClickAttemptView(x, y, at, msaaClick.Method, reportHit, match));
                lastClick = msaaClick;
                lastHit = reportHit;
                lastSource = source;
                lastMatch = match;

                if (match == true)
                {
                    break;
                }
            }

            bool? suspectNoop = lastMatch is null
                ? null
                : lastMatch == false && lastClick?.Observed is { Changed: false };

            return BuildClickRef(
                probe, false, lastClick!, attempts, lastMatch, lastSource, suspectNoop, lastHit);
        }

        throw new ToolException(
            "E_PATTERN_UNSUPPORTED",
            "MSAA 控件没有默认动作，且无法按坐标点击",
            new JsonObject { ["ref"] = probe.Ref });
    }

    private static (int X, int Y) MsaaPointFor((int Left, int Top, int Width, int Height) bounds, string at)
    {
        int width = Math.Max(1, bounds.Width);
        int height = Math.Max(1, bounds.Height);
        int x = at switch
        {
            "label" => bounds.Left + Math.Max(1, width / 4),
            "value" => bounds.Left + Math.Max(1, width * 3 / 4),
            _ => bounds.Left + width / 2,
        };
        int y = bounds.Top + height / 2;

        return (
            Math.Clamp(x, bounds.Left, bounds.Left + Math.Max(0, width - 1)),
            Math.Clamp(y, bounds.Top, bounds.Top + Math.Max(0, height - 1)));
    }
}
