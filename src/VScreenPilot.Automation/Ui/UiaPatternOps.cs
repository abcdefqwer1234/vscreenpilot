using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Interop.UIAutomationClient;
using VScreenPilot.Interop;

namespace VScreenPilot.Uia;

/// <summary>Patterns：UiaService 的拆分子集。</summary>
internal sealed class UiaPatternOps
{
    private readonly UiaService _core;

    public UiaPatternOps(UiaService core) => _core = core;
    /// <summary>
    /// 在指定屏幕坐标尝试 UIA 的 InvokePattern；成功则不需要移动光标。
    /// </summary>
    public bool TryInvokeAtPoint(
        int x, int y, int? expectedPid, out UiaElementInfo? info,
        Func<UiaElementInfo, bool>? confirm = null)
    {
        lock (_core._sync)
        {
            info = null;
            IUIAutomationElement? element = null;
            object? pattern = null;

            try
            {
                var point = new tagPOINT { x = x, y = y };
                element = _core._automation.ElementFromPoint(point);
                if (element is null)
                {
                    return false;
                }

                info = _core.Factory.Describe(element, cached: false);

                // 点上的元素可能属于覆盖在上面的其他进程（宿主窗口、WebView 等）。
                // 只对本会话的目标进程执行 UIA Invoke，否则交回消息注入路径。
                if (expectedPid.HasValue &&
                    (info is null || info.ProcessId != expectedPid.Value))
                {
                    return false;
                }

                // 破坏性目标护栏：调用方可在真正 Invoke 前拒绝该元素。
                // 回调抛出的 ToolException 会原样穿透，不会被“不支持”吞掉。
                if (info is not null && confirm is not null && !confirm(info))
                {
                    return false;
                }

                pattern = element.GetCurrentPattern(UiaService.InvokePatternId);
                if (pattern is IUIAutomationInvokePattern invoke)
                {
                    invoke.Invoke();
                    return true;
                }
            }
            catch (COMException)
            {
                return false;
            }
            catch (InvalidCastException)
            {
                return false;
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(pattern);
                UiaElementFactoryOps.ReleaseElement(element);
            }

            return false;
        }
    }

    /// <summary>
    /// 只读命中测试：返回屏幕坐标下的 UIA 元素，不触发任何 pattern。
    /// 用于点击前报告 hit_element，避免“点到了什么”只能靠猜。
    /// </summary>
    public UiaElementInfo? DescribeAtPoint(int x, int y, int? expectedPid)
    {
        lock (_core._sync)
        {
            IUIAutomationElement? element = null;

            try
            {
                element = _core._automation.ElementFromPoint(new tagPOINT { x = x, y = y });
                if (element is null)
                {
                    return null;
                }

                UiaElementInfo? info = _core.Factory.Describe(element, cached: false);

                if (info is null)
                {
                    return null;
                }

                // 命中测试同样必须限定在本会话目标进程，避免读到覆盖层的其他应用。
                if (expectedPid.HasValue && info.ProcessId != expectedPid.Value)
                {
                    return null;
                }

                return info;
            }
            catch (COMException)
            {
                return null;
            }
            catch (InvalidCastException)
            {
                return null;
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(element);
            }
        }
    }

    /* ------------------------------------------------------------------ */
    /* 语义动作                                                            */
    /* ------------------------------------------------------------------ */

    public void FocusElement(IUIAutomationElement element)
    {
        lock (_core._sync)
        {
            element.SetFocus();
        }
    }

    /// <summary>按指定模式触发；Auto 依次尝试 Invoke → Toggle → SelectionItem → ExpandCollapse → Legacy。</summary>
    public (bool Ok, string? Strategy) TryInvoke(
        IUIAutomationElement element, UiaInvokePattern pattern = UiaInvokePattern.Auto)
    {
        lock (_core._sync)
        {
            switch (pattern)
            {
                case UiaInvokePattern.Invoke:
                    return TryWithPattern<IUIAutomationInvokePattern>(
                        element, UiaService.InvokePatternId, item => item.Invoke(), "Invoke");

                case UiaInvokePattern.Toggle:
                    return TryWithPattern<IUIAutomationTogglePattern>(
                        element, UiaService.TogglePatternId, item => item.Toggle(), "Toggle");

                case UiaInvokePattern.Select:
                    return TryWithPattern<IUIAutomationSelectionItemPattern>(
                        element, UiaService.SelectionItemPatternId, item => item.Select(), "SelectionItem");

                case UiaInvokePattern.Expand:
                    return TryWithPattern<IUIAutomationExpandCollapsePattern>(
                        element, UiaService.ExpandCollapsePatternId, item => item.Expand(), "ExpandCollapse");

                case UiaInvokePattern.Legacy:
                    return TryLegacyInvoke(element);

                default:
                    (bool Ok, string? Strategy) result = TryWithPattern<IUIAutomationInvokePattern>(
                        element, UiaService.InvokePatternId, item => item.Invoke(), "Invoke");

                    if (result.Ok)
                    {
                        return result;
                    }

                    result = TryWithPattern<IUIAutomationTogglePattern>(
                        element, UiaService.TogglePatternId, item => item.Toggle(), "Toggle");

                    if (result.Ok)
                    {
                        return result;
                    }

                    result = TryWithPattern<IUIAutomationSelectionItemPattern>(
                        element, UiaService.SelectionItemPatternId, item => item.Select(), "SelectionItem");

                    if (result.Ok)
                    {
                        return result;
                    }

                    result = TryWithPattern<IUIAutomationExpandCollapsePattern>(
                        element, UiaService.ExpandCollapsePatternId, item => item.Expand(), "ExpandCollapse");

                    return result.Ok ? result : TryLegacyInvoke(element);
            }
        }
    }

    /// <summary>滚动到可见；不支持 ScrollItem 的控件返回 false，由调用方保持原行为。</summary>
    internal (bool Ok, string? Strategy) TryScrollIntoView(IUIAutomationElement element) =>
        TryWithPattern<IUIAutomationScrollItemPattern>(
            element, UiaService.ScrollItemPatternId, pattern => pattern.ScrollIntoView(), "ScrollItem");

    /// <summary>读取 ScrollPattern 的可滚动状态与垂直百分比；不支持时 Ok=false。</summary>
    internal (bool Ok, bool Scrollable, double Percent) GetScrollState(IUIAutomationElement element)
    {
        lock (_core._sync)
        {
            try
            {
                if (element.GetCurrentPattern(UiaService.ScrollPatternId) is not IUIAutomationScrollPattern pattern)
                {
                    return (false, false, -1);
                }

                return (true, pattern.CurrentVerticallyScrollable != 0, pattern.CurrentVerticalScrollPercent);
            }
            catch (COMException)
            {
                return (false, false, -1);
            }
        }
    }

    /// <summary>按 ScrollAmount 垂直滚动；返回滚动后的状态。</summary>
    internal (bool Ok, bool Scrollable, double Percent) ScrollVertical(
        IUIAutomationElement element, ScrollAmount amount)
    {
        lock (_core._sync)
        {
            try
            {
                if (element.GetCurrentPattern(UiaService.ScrollPatternId) is not IUIAutomationScrollPattern pattern)
                {
                    return (false, false, -1);
                }

                pattern.Scroll(ScrollAmount.ScrollAmount_NoAmount, amount);
                return (true, pattern.CurrentVerticallyScrollable != 0, pattern.CurrentVerticalScrollPercent);
            }
            catch (COMException)
            {
                return (false, false, -1);
            }
        }
    }

    /// <summary>设置垂直滚动百分比；水平保持不动。</summary>
    internal (bool Ok, bool Scrollable, double Percent) SetVerticalScrollPercent(
        IUIAutomationElement element, double percent)
    {
        lock (_core._sync)
        {
            try
            {
                if (element.GetCurrentPattern(UiaService.ScrollPatternId) is not IUIAutomationScrollPattern pattern)
                {
                    return (false, false, -1);
                }

                pattern.SetScrollPercent(-1, Math.Clamp(percent, 0, 100));
                return (true, pattern.CurrentVerticallyScrollable != 0, pattern.CurrentVerticalScrollPercent);
            }
            catch (COMException)
            {
                return (false, false, -1);
            }
        }
    }

    internal (bool Ok, string? Strategy) TryLegacyInvoke(IUIAutomationElement element) =>
        TryWithPattern<IUIAutomationLegacyIAccessiblePattern>(
            element,
            UiaService.LegacyIAccessiblePatternId,
            pattern =>
            {
                if (string.IsNullOrEmpty(pattern.CurrentDefaultAction))
                {
                    throw new InvalidOperationException("no default action");
                }

                pattern.DoDefaultAction();
            },
            "LegacyIAccessible");

    internal (bool Ok, string? Strategy) TryWithPattern<T>(
        IUIAutomationElement element, int patternId, Action<T> action, string strategy)
        where T : class
    {
        object? pattern = null;

        try
        {
            pattern = element.GetCurrentPattern(patternId);
            if (pattern is not T typed)
            {
                return (false, null);
            }

            action(typed);
            return (true, strategy);
        }
        catch (COMException)
        {
            return (false, null);
        }
        catch (InvalidCastException)
        {
            return (false, null);
        }
        catch (InvalidOperationException)
        {
            return (false, null);
        }
        finally
        {
            UiaElementFactoryOps.ReleaseElement(pattern);
        }
    }

    /// <summary>读取 Toggle/Selection/Expand 状态与当前可用的 UIA 模式。</summary>
    public UiaElementObservation Observe(IUIAutomationElement element)
    {
        lock (_core._sync)
        {
            bool? toggle = null;
            bool? selected = null;
            bool? expanded = null;
            string? expandedState = null;
            var patterns = new List<string>();

            object? pattern = null;

            try
            {
                pattern = GetPatternOrNull(element, UiaService.TogglePatternId);

                if (pattern is IUIAutomationTogglePattern togglePattern)
                {
                    patterns.Add("Toggle");
                    toggle = togglePattern.CurrentToggleState switch
                    {
                        ToggleState.ToggleState_On => true,
                        ToggleState.ToggleState_Off => false,
                        _ => null,
                    };
                }
            }
            catch (COMException)
            {
                // provider 不支持该模式。
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(pattern);
            }

            try
            {
                pattern = GetPatternOrNull(element, UiaService.SelectionItemPatternId);

                if (pattern is IUIAutomationSelectionItemPattern selection)
                {
                    patterns.Add("SelectionItem");
                    selected = selection.CurrentIsSelected != 0;
                }
            }
            catch (COMException)
            {
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(pattern);
            }

            try
            {
                pattern = GetPatternOrNull(element, UiaService.ExpandCollapsePatternId);

                if (pattern is IUIAutomationExpandCollapsePattern expand)
                {
                    patterns.Add("ExpandCollapse");
                    expandedState = expand.CurrentExpandCollapseState.ToString();
                    expanded = expand.CurrentExpandCollapseState switch
                    {
                        ExpandCollapseState.ExpandCollapseState_Expanded => true,
                        ExpandCollapseState.ExpandCollapseState_Collapsed => false,
                        _ => null,
                    };
                }
            }
            catch (COMException)
            {
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(pattern);
            }

            foreach ((int id, string name) in PatternNames)
            {
                if (patterns.Contains(name, StringComparer.Ordinal))
                {
                    continue;
                }

                object? probe = null;

                try
                {
                    probe = GetPatternOrNull(element, id);

                    if (probe is not null)
                    {
                        patterns.Add(name);
                    }
                }
                catch (COMException)
                {
                }
                finally
                {
                    UiaElementFactoryOps.ReleaseElement(probe);
                }
            }

            bool? valueReadOnly = null;

            try
            {
                pattern = GetPatternOrNull(element, UiaService.ValuePatternId);

                if (pattern is IUIAutomationValuePattern valuePattern)
                {
                    valueReadOnly = valuePattern.CurrentIsReadOnly != 0;
                }
            }
            catch (COMException)
            {
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(pattern);
            }

            return new UiaElementObservation(
                toggle, selected, expanded, expandedState, patterns, valueReadOnly);
        }
    }

    /// <summary>读取 LegacyIAccessiblePattern 的 value/name/description/help/role/state。</summary>
    public UiaLegacyReadResult ReadLegacy(IUIAutomationElement element)
    {
        lock (_core._sync)
        {
            object? pattern = null;

            try
            {
                pattern = GetPatternOrNull(element, UiaService.LegacyIAccessiblePatternId);

                if (pattern is not IUIAutomationLegacyIAccessiblePattern legacy)
                {
                    return new UiaLegacyReadResult(null, null, null, null, null, null);
                }

                return new UiaLegacyReadResult(
                    EmptyToNull(SafeRead(() => legacy.CurrentValue)),
                    EmptyToNull(SafeRead(() => legacy.CurrentName)),
                    EmptyToNull(SafeRead(() => legacy.CurrentDescription)),
                    EmptyToNull(SafeRead(() => legacy.CurrentHelp)),
                    SafeReadUInt(() => legacy.CurrentRole),
                    SafeReadUInt(() => legacy.CurrentState));
            }
            catch (COMException)
            {
                return new UiaLegacyReadResult(null, null, null, null, null, null);
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(pattern);
            }
        }
    }

    /// <summary>读取 UIA 字符串属性；属性不存在时返回 null。</summary>
    public string? ReadStringProperty(IUIAutomationElement element, int propertyId)
    {
        lock (_core._sync)
        {
            try
            {
                object value = element.GetCurrentPropertyValue(propertyId);
                return value switch
                {
                    null => null,
                    string text => string.IsNullOrEmpty(text) ? null : text,
                    _ => string.IsNullOrEmpty(value.ToString()) ? null : value.ToString(),
                };
            }
            catch (Exception exception) when (
                exception is COMException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }
    }

    private object? GetPatternOrNull(IUIAutomationElement element, int patternId)
    {
        try
        {
            return element.GetCurrentPattern(patternId);
        }
        catch (COMException)
        {
            return null;
        }
        catch (InvalidCastException)
        {
            return null;
        }
    }

    private static string? SafeRead(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static uint? SafeReadUInt(Func<uint> read)
    {
        try
        {
            return read();
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrEmpty(value) ? null : value;

    private static readonly (int Id, string Name)[] PatternNames =
    {
        (UiaService.InvokePatternId, "Invoke"),
        (UiaService.ValuePatternId, "Value"),
        (UiaService.TextPatternId, "Text"),
        (UiaService.ScrollItemPatternId, "ScrollItem"),
        (UiaService.LegacyIAccessiblePatternId, "LegacyIAccessible"),
    };

    /// <summary>通过 ValuePattern 写值；Failure 非空表示写值调用本身失败。</summary>
    public UiaSetValueResult TrySetValue(IUIAutomationElement element, string value)
    {
        lock (_core._sync)
        {
            object? pattern = null;

            try
            {
                try
                {
                    pattern = element.GetCurrentPattern(UiaService.ValuePatternId);
                }
                catch (COMException)
                {
                    return new UiaSetValueResult(false, false, null, null);
                }

                if (pattern is not IUIAutomationValuePattern valuePattern)
                {
                    return new UiaSetValueResult(false, false, null, null);
                }

                bool readOnly;

                try
                {
                    readOnly = valuePattern.CurrentIsReadOnly != 0;
                }
                catch (COMException)
                {
                    readOnly = false;
                }

                if (readOnly)
                {
                    return new UiaSetValueResult(true, true, ReadValuePattern(valuePattern), null);
                }

                try
                {
                    valuePattern.SetValue(value);
                }
                catch (COMException exception)
                {
                    return new UiaSetValueResult(
                        false, false, null, $"0x{exception.HResult:X8} {exception.Message}");
                }

                return new UiaSetValueResult(true, false, ReadValuePattern(valuePattern), null);
            }
            finally
            {
                UiaElementFactoryOps.ReleaseElement(pattern);
            }
        }
    }

    internal string? ReadValuePattern(IUIAutomationValuePattern pattern)
    {
        try
        {
            return _core.TextOps.SafeString(pattern.CurrentValue);
        }
        catch (COMException)
        {
            // 写入可能成功，但 provider 不支持回读。
            return null;
        }
    }
}
