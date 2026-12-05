using System.Text.Json.Nodes;
using VScreenPilot.Apps;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Interop;
using VScreenPilot.Platform.Displays;
using VScreenPilot.Errors;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Session;

/// <summary>虚拟屏生命周期的回调。</summary>
internal sealed record DisplayCallbacks(
    Func<bool> IsDisposed, Action<DisplayInfo> OnReady, Action OnRemoved, Action SaveState);

/// <summary>虚拟屏的几何参数。</summary>
internal sealed record DisplayGeometry(
    int Width, int Height, int Refresh, DisplayMode Mode = DisplayMode.Virtual,
    bool AllowPhysicalFallback = false);

/// <summary>显示状态：只存字段，不做逻辑；由 <see cref="VirtualDisplayController"/> 在会话锁内读写。</summary>
internal sealed class DisplayStateStore
{
    public DisplayInfo? VirtualDisplay { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public int Index { get; set; } = -1;
    public bool Initialized { get; set; }
    public bool PositionFallback { get; set; }
    public int RecreateCount { get; set; }
    public int VddReopenCount { get; set; }
    public int RecoveredIndex { get; set; } = -1;
    public string RecoveredDevice { get; set; } = string.Empty;
    public int RecoveredPid { get; set; }
    public string RecoveredStartedAt { get; set; } = string.Empty;
    public string RecoveredSavedAt { get; set; } = string.Empty;
    public long LastGeometryCheckTicks;
    public bool SelfHealed { get; set; }
    public int SelfHealCount { get; set; }
    public string? LastSelfHealReason { get; set; }
    public bool AdoptedOrphan { get; set; }

    /// <summary>absent | mounting | ready | degraded | lost | recovering | faulted | failed</summary>
    public string DisplayState { get; set; } = "absent";
    public long DisplayEpoch;
    public DisplayInfo? LastGeometry { get; set; }
    public string RecoveryStage { get; set; } = string.Empty;
    public string? LastRecoveryError { get; set; }
    public int RecoveryAttempts { get; set; }
    public uint LastWudfEventId { get; set; }

    /// <summary>请求模式被驱动拒绝、已回退到可用模式时为 true。</summary>
    public bool DisplayDegraded { get; set; }
    public int RequestedWidth { get; set; }
    public int RequestedHeight { get; set; }
    public int ActualWidth { get; set; }
    public int ActualHeight { get; set; }
    public IReadOnlyList<string> SupportedModes { get; set; } = [];

    public void SetState(string state)
    {
        if (string.Equals(DisplayState, state, StringComparison.Ordinal))
        {
            return;
        }

        DisplayState = state;
        Interlocked.Increment(ref DisplayEpoch);
    }

    public void NoteRecovery(string stage, Exception? error = null)
    {
        RecoveryAttempts++;
        RecoveryStage = stage;
        LastRecoveryError = error?.Message;
        SetState("recovering");
    }
}

/// <summary>
/// 虚拟屏控制：VDD 打开/心跳、ADD/REMOVE、孤儿屏接管、几何自愈、位置回退。
/// 所有 public 入口都假定调用方已持有会话锁（与旧实现一致）。
/// </summary>
internal sealed class VirtualDisplayController : IWorkAreaProvider
{
    internal readonly object _gate;
    internal readonly LogRing _log;
    internal readonly string _profile;
    internal readonly Func<bool> _isDisposed;
    internal readonly Action<DisplayInfo> _onReady;
    internal readonly Action _onRemoved;
    internal readonly Action _saveState;
    internal int _width;
    internal int _height;
    internal int _refresh;
    internal readonly DisplayMode _mode;
    internal readonly bool _allowPhysicalFallback;
    internal DisplayMode _effectiveMode;
    private Thread? _watchdogThread;
    private volatile bool _watchdogRunning;
    private int _watchdogStarted;
    private long _lastRecoveryTicks;
    private int _recovering;
    internal readonly VirtualCreateOps CreateOps;
    internal readonly VirtualAdoptOps AdoptOps;
    internal readonly VirtualLifecycleOps LifecycleOps;

    public DisplayMode Mode => _mode;

    public DisplayMode EffectiveMode => _effectiveMode;

    public string Isolation => _effectiveMode == DisplayMode.Physical ? "none" : "shared_desktop";

    public bool IsPhysical => _effectiveMode == DisplayMode.Physical;

    public string DisplayState =>
        _effectiveMode == DisplayMode.Physical ? "ready" : State.DisplayState;

    public WorkArea? CurrentWorkArea
    {
        get
        {
            if (_effectiveMode == DisplayMode.Physical)
            {
                DisplayTopology.WorkAreaInfo area = DisplayTopology.PrimaryWorkArea();
                return new WorkArea(area.X, area.Y, area.Width, area.Height, (int)area.Dpi, area.Device, DisplayMode.Physical);
            }

            return State.VirtualDisplay is { Attached: true } display
                ? new WorkArea(display.X, display.Y, display.Width, display.Height, (int)display.Dpi, display.DeviceName, DisplayMode.Virtual)
                : null;
        }
    }

    public bool DisplayReady =>
        _effectiveMode == DisplayMode.Physical ||
        State.VirtualDisplay is { Attached: true } && State.DisplayState is "ready" or "degraded";

    public DisplayInfo? OwnDisplay() => _effectiveMode == DisplayMode.Physical
        ? PhysicalDisplay()
        : AdoptOps.OwnDisplay();

    public bool TryRemove() => _effectiveMode == DisplayMode.Physical
        ? false
        : LifecycleOps.TryRemove();

    public VirtualDisplayController(
        object gate,
        LogRing log,
        string profile,
        DisplayCallbacks callbacks,
        DisplayGeometry geometry)
    {
        CreateOps = new VirtualCreateOps(this);
        AdoptOps = new VirtualAdoptOps(this);
        LifecycleOps = new VirtualLifecycleOps(this);
        _gate = gate;
        _log = log;
        _profile = profile;
        _isDisposed = callbacks.IsDisposed;
        _onReady = callbacks.OnReady;
        _onRemoved = callbacks.OnRemoved;
        _saveState = callbacks.SaveState;
        _width = geometry.Width;
        _height = geometry.Height;
        _refresh = geometry.Refresh;
        _mode = geometry.Mode;
        _allowPhysicalFallback = geometry.AllowPhysicalFallback;
        _effectiveMode = geometry.Mode == DisplayMode.Physical ? DisplayMode.Physical : DisplayMode.Virtual;
    }

    public VddDevice Vdd { get; } = new();

    public DisplayStateStore State { get; } = new();

    public DisplayInfo EnsureFast() => EnsureFast(allowMount: true);

    /// <summary>
    /// 快速路径：只在显示已就绪时返回。allowMount=false 时，已初始化但显示丢失会立即
    /// 返回 E_DISPLAY_LOST，而不是进入可能持续数秒的自愈流程。
    /// </summary>
    public DisplayInfo EnsureFast(bool allowMount)
    {
        if (_effectiveMode == DisplayMode.Physical)
        {
            return PhysicalDisplay();
        }

#if DEBUG
        // 仅 Debug：可控丢屏注入，用于验证 capture_screen/环境查询的快速失败路径。
        if (TestFaults.DisplayLost)
        {
            throw DisplayLostException();
        }
#endif

        if (Volatile.Read(ref _recovering) != 0)
        {
            throw DisplayLostException();
        }

        if (TryGetReady(out DisplayInfo ready))
        {
            return ready;
        }

        if (!allowMount && State.Initialized && State.VirtualDisplay is not null)
        {
            throw DisplayLostException();
        }

        return Ensure();
    }

    /// <summary>不触发挂载/恢复，仅判断当前是否已有可截图的工作区。</summary>
    public bool TryGetReady(out DisplayInfo display)
    {
        display = null!;

        if (_effectiveMode == DisplayMode.Physical)
        {
            display = PhysicalDisplay();
            return true;
        }

#if DEBUG
        if (TestFaults.DisplayLost)
        {
            return false;
        }
#endif

        if (Volatile.Read(ref _recovering) != 0)
        {
            return false;
        }

        DisplayInfo? current = State.VirtualDisplay;

        // 快速路径也必须验证拓扑：外接摘屏后 Attached 可能仍是旧值，
        // 直接返回会让 capture_screen 在已消失的坐标上截到黑图。
        if (current is { Attached: true } && Vdd.IsOpen && CreateOps.GeometryStillValid(current))
        {
            display = current;
            return true;
        }

        return false;
    }

    public ToolException DisplayLostException()
    {
        DisplayInfo? last = State.VirtualDisplay ?? State.LastGeometry;

        return new ToolException(
            "E_DISPLAY_LOST",
            "显示当前不可用；已有工作区已丢失或正在恢复",
            new JsonObject
            {
                ["display_state"] = State.DisplayState,
                ["device"] = State.DeviceName,
                ["display_mode"] = _effectiveMode == DisplayMode.Physical ? "physical" : "virtual",
                ["last_geometry"] = last is { } geometry
                    ? new JsonObject
                    {
                        ["x"] = geometry.X,
                        ["y"] = geometry.Y,
                        ["width"] = geometry.Width,
                        ["height"] = geometry.Height,
                    }
                    : null,
                ["retry_after_ms"] = 500,
            },
            retryable: true,
            hint: "稍后重试，或调用 ensure_display 显式挂载/恢复；physical 模式可绕过 VDD",
            stage: "display");
    }

    /// <summary>按需构造虚拟屏；幂等，必要时自愈。physical/auto 模式下不碰 VDD。</summary>
    public DisplayInfo Ensure()
    {
        lock (_gate)
        {
            if (_isDisposed())
            {
                throw new ToolException("E_RELEASED", "会话已结束，无法重新建立虚拟屏");
            }

            if (_effectiveMode == DisplayMode.Physical)
            {
                return PublishPhysical();
            }

#if DEBUG
            if (TestFaults.DisplayLost)
            {
                throw DisplayLostException();
            }
#endif

            State.SetState(State.DisplayState == "ready" ? "ready" : "mounting");

            try
            {
                DisplayInfo? current = TryReuseCurrent();

                if (current is not null)
                {
                    return Publish(current, selfHealReason: null);
                }

                string? selfHealReason = PrepareDriver();

                bool configured = false;
                bool displayAdded = false;
                DisplayInfo? existing = OwnDisplay();

                existing = AdoptOps.AdoptOrphanIfNeeded(
                    existing, ref configured, ref displayAdded, ref selfHealReason);
                existing = AdoptOps.ReconcileExisting(
                    ref existing, ref configured, ref displayAdded, ref selfHealReason);

                string? targetDevice = PrepareDisplay(existing, ref configured, ref displayAdded);
                EnsureMode(targetDevice, ref configured, displayAdded);
                DisplayInfo activated = RequireActivated(targetDevice, displayAdded);

                return Publish(activated, selfHealReason);
            }
            catch (ToolException exception)
            {
                if (_mode == DisplayMode.Auto && _allowPhysicalFallback && IsVirtualFault(exception.Code))
                {
                    _effectiveMode = DisplayMode.Physical;
                    State.RecoveryStage = "physical_fallback";
                    _log.Warn(
                        $"VDD 不可用（{exception.Code}），已按 VSP_ALLOW_PHYSICAL_FALLBACK=1 回退 physical；" +
                        "physical 模式不隔离用户桌面");
                    return PublishPhysical();
                }

                State.LastRecoveryError = exception.Message;
                State.SetState(exception.Code is "E_VDD_DEVICE" or "E_VDD_RECOVERY_REQUIRED"
                    ? "failed"
                    : "degraded");

                if (State.RecoveryAttempts >= 3 && State.DisplayState == "failed")
                {
                    throw new ToolException(
                        "E_VDD_RECOVERY_REQUIRED",
                        "VDD 恢复阶梯连续失败，需要显式恢复",
                        new JsonObject
                        {
                            ["original_code"] = exception.Code,
                            ["original_message"] = exception.Message,
                            ["recovery_attempts"] = State.RecoveryAttempts,
                            ["recovery_stage"] = State.RecoveryStage,
                            ["device_status"] = exception.Details is JsonObject details
                                ? details["device_status"]?.DeepClone()
                                : null,
                            ["pnp_problem_code"] = exception.Details is JsonObject pnp
                                ? pnp["pnp_problem_code"]?.DeepClone()
                                : null,
                        },
                        retryable: false,
                        hint: "运行 --recover-display（管理员权限），或重启系统",
                        stage: "display");
                }

                throw;
            }
        }
    }

    private static bool IsVirtualFault(string code) =>
        code is "E_DISPLAY_LOST" or "E_VDD_DEVICE" or "E_VDD_IO" or "E_VDD_OPEN"
            or "E_VDD_NOT_MOUNTED" or "E_VDD_RECOVERY_REQUIRED" or "E_DRIVER"
            or "E_DRIVER_OPEN" or "E_DISPLAY_ADD" or "E_DISPLAY_MODE";

    private DisplayInfo PhysicalDisplay()
    {
        DisplayTopology.WorkAreaInfo area = DisplayTopology.PrimaryWorkArea();

        return new DisplayInfo(
            area.Device,
            "physical work area",
            "physical",
            Attached: true,
            Primary: true,
            area.X,
            area.Y,
            area.Width,
            area.Height,
            Frequency: 60,
            Dpi: area.Dpi);
    }

    private DisplayInfo PublishPhysical()
    {
        DisplayInfo display = PhysicalDisplay();
        bool changed = State.VirtualDisplay is null ||
                       State.VirtualDisplay.X != display.X ||
                       State.VirtualDisplay.Y != display.Y ||
                       State.VirtualDisplay.Width != display.Width ||
                       State.VirtualDisplay.Height != display.Height;

        State.VirtualDisplay = display;
        State.DeviceName = display.DeviceName;
        State.Initialized = true;
        State.LastGeometry = display;
        State.SetState("ready");

        if (changed)
        {
            _onReady(display);
            _log.Info($"physical 工作区就绪: {display}");
        }

        return display;
    }

    private DisplayInfo? TryReuseCurrent()
    {
        if (State.VirtualDisplay is { Attached: true } current &&
            Vdd.IsOpen &&
            CreateOps.GeometryStillValid(current))
        {
            return current;
        }

        return null;
    }

    private string? PrepareDriver()
    {
        string? selfHealReason = null;

        VddStatusDetail status = VddDevice.QueryStatusDetail();

        if (!status.IsOk)
        {
            throw new ToolException(
                "E_VDD_DEVICE",
                $"Parsec VDD 驱动状态异常: {status.Status}" +
                (status.ProblemCode > 0 ? $" (PnP {status.ProblemCode})" : string.Empty),
                new JsonObject
                {
                    ["device_status"] = status.Status.ToString(),
                    ["pnp_problem_code"] = status.ProblemCode == 0 ? null : status.ProblemCode,
                    ["device_present"] = status.DevicePresent,
                    ["interface_present"] = status.InterfacePresent,
                    ["recovery_hint"] = status.ProblemCode == 43
                        ? "--recover-display"
                        : status.DevicePresent ? "--doctor" : "install-driver.ps1",
                },
                retryable: false,
                hint: status.ProblemCode == 43
                    ? "VDD 设备处于 CM_PROB_FAILED_POST_START(43)；运行 --recover-display 重启设备"
                    : "按 details.pnp_problem_code 处置；先用 --doctor 确认设备/接口状态",
                stage: "display");
        }

        if (Vdd.NeedsReopen)
        {
            _log.Warn(
                $"VDD 心跳异常 (faulted={Vdd.IsFaulted}, age={Vdd.HeartbeatAgeMs}ms, " +
                $"failures={Vdd.ConsecutiveUpdateFailures})，重新打开设备");
            Vdd.Dispose();
            State.VddReopenCount++;
            selfHealReason = "vdd_reopen";
        }

        if (!Vdd.TryOpen(out int openError))
        {
            throw new ToolException(
                status.InterfacePresent ? "E_VDD_OPEN" : "E_VDD_DEVICE",
                $"打开 VDD 设备失败 (Win32 {openError})",
                new JsonObject
                {
                    ["win32_error"] = openError,
                    ["interface_present"] = status.InterfacePresent,
                    ["reason"] = status.InterfacePresent ? "open_failed" : "interface_absent",
                },
                retryable: false,
                hint: status.InterfacePresent
                    ? "检查权限/驱动；必要时运行 --recover-display"
                    : "驱动接口不存在；检查设备是否被禁用或需要重启 PnP 设备",
                stage: "display");
        }

        Vdd.StartKeepAlive();
        return selfHealReason;
    }

    private string? PrepareDisplay(DisplayInfo? existing, ref bool configured, ref bool displayAdded)
    {
        string? targetDevice = existing?.DeviceName;

        if (!configured && State.Index < 0)
        {
            CreateOps.CreateNewDisplay(ref targetDevice, ref displayAdded);
        }

        return targetDevice;
    }

    private void EnsureMode(string? targetDevice, ref bool configured, bool displayAdded)
    {
        if (configured)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(targetDevice))
        {
            LifecycleOps.RemoveDisplayAfterEnsureFailure(displayAdded);
            throw new ToolException("E_DISPLAY_ADD", "无法确定本次虚拟屏的 device");
        }

        configured = CreateOps.TryActivateDisplay(targetDevice, out string? failure);

        if (configured)
        {
            if (State.DisplayDegraded)
            {
                State.SetState("degraded");
            }

            return;
        }

        LifecycleOps.RemoveDisplayAfterEnsureFailure(displayAdded);
        throw new ToolException(
            "E_DISPLAY_MODE",
            $"虚拟显示器模式/坐标未稳定（请求 {_width}×{_height}@{_refresh}）",
            new JsonObject
            {
                ["detail"] = failure,
                ["device"] = targetDevice,
                ["requested_width"] = State.RequestedWidth,
                ["requested_height"] = State.RequestedHeight,
                ["supported_modes"] = new JsonArray(
                    State.SupportedModes
                        .Select(mode => (JsonNode?)JsonValue.Create(mode))
                        .ToArray()),
                ["reason"] = "unsupported_mode",
            },
            retryable: false,
            hint: "换一个受 VDD/EDID 支持的分辨率；details.supported_modes 给出候选",
            stage: "display");
    }

    private DisplayInfo RequireActivated(string? targetDevice, bool displayAdded)
    {
        DisplayInfo? activated = DisplayTopology.FindParsecDisplayByDevice(targetDevice);

        if (activated is not null)
        {
            return activated;
        }

        LifecycleOps.RemoveDisplayAfterEnsureFailure(displayAdded);
        string code = VddDevice.QueryStatus() == VddDeviceStatus.Ok
            ? "E_VDD_NOT_MOUNTED"
            : "E_DISPLAY_ADD";
        throw new ToolException(
            code,
            "虚拟显示器激活后消失",
            new JsonObject
            {
                ["device"] = targetDevice,
                ["device_status"] = VddDevice.QueryStatus().ToString(),
            },
            retryable: false,
            hint: "运行 ensure_display 重试，或使用 VSP_DISPLAY_MODE=physical",
            stage: "display");
    }

    private DisplayInfo Publish(DisplayInfo activated, string? selfHealReason)
    {
        State.VirtualDisplay = activated;
        State.DeviceName = activated.DeviceName;
        State.Initialized = true;
        State.LastGeometry = activated;
        State.SetState(State.DisplayDegraded ? "degraded" : "ready");
        State.RecoveryStage = string.Empty;
        State.LastRecoveryError = null;
        State.ActualWidth = activated.Width;
        State.ActualHeight = activated.Height;
        State.SupportedModes = DisplayTopology.EnumerateModes(activated.DeviceName);
        Interlocked.Exchange(ref State.LastGeometryCheckTicks, Environment.TickCount64);

        if (selfHealReason is not null)
        {
            NoteSelfHeal(selfHealReason);
        }

        _onReady(activated);
        _log.Info($"环境就绪: {activated}");
        _saveState();
        EnsureWatchdog();
        return activated;
    }

    /// <summary>
    /// 不同 profile 同时启动时串行化“ADD + 解析 device”，避免抢同一个 slot 或同一块新屏。
    /// 拿不到锁时返回 null（降级为不串行）；设备身份校验仍会防止认领错屏。
    /// </summary>
    internal Mutex? TryAcquireDisplayAllocation(out bool held)
    {
        held = false;

        try
        {
            var allocation = new Mutex(false, @"Local\VScreenPilot_DisplayAlloc");

            try
            {
                held = allocation.WaitOne(TimeSpan.FromSeconds(15));
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }

            return allocation;
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            return null;
        }
    }

    internal void ReleaseDisplayAllocation(Mutex? allocation, bool held)
    {
        if (allocation is null)
        {
            return;
        }

        try
        {
            if (held)
            {
                allocation.ReleaseMutex();
            }
        }
        catch (Exception exception)
        {
            // 释放失败不应覆盖原始错误。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
        finally
        {
            allocation.Dispose();
        }
    }

    internal void NoteSelfHeal(string reason)
    {
        State.SelfHealed = true;
        State.SelfHealCount++;
        State.LastSelfHealReason = reason;
        _log.Info($"自愈 [{reason}] 累计={State.SelfHealCount}");
    }

    internal (int X, int Y) ExpectedPosition()
    {
        DisplayInfo? primary = DisplayTopology.FindPrimary();

        if (primary is null)
        {
            return (State.VirtualDisplay?.X ?? 0, State.VirtualDisplay?.Y ?? 0);
        }

        // 多 profile 不能都放在主屏右侧同一点：默认 profile 偏移 0，
        // 其他 profile 用稳定哈希取 1..7 个屏宽，避免互相覆盖。
        int offset = CreateOps.DisplayOffset();

        return (primary.X + primary.Width + offset, primary.Y);
    }

    private void EnsureWatchdog()
    {
        if (_effectiveMode == DisplayMode.Physical)
        {
            return;
        }

        if (Interlocked.Exchange(ref _watchdogStarted, 1) != 0)
        {
            return;
        }

        _watchdogRunning = true;
        _watchdogThread = new Thread(WatchdogLoop)
        {
            IsBackground = true,
            Name = "VspDisplayWatchdog",
        };
        _watchdogThread.Start();
    }

    private void WatchdogLoop()
    {
        while (_watchdogRunning && !_isDisposed())
        {
            try
            {
                Thread.Sleep(500);
                TickWatchdog();
            }
            catch (Exception exception)
            {
                _log.Warn($"显示看门狗异常: {exception.Message}");
            }
        }
    }

    private void TickWatchdog()
    {
        if (_effectiveMode == DisplayMode.Physical || _isDisposed())
        {
            return;
        }

        if (State.VirtualDisplay is not { Attached: true })
        {
            return;
        }

        if (Vdd.IsFaulted || Vdd.HeartbeatAgeMs > 3_000)
        {
            if (State.DisplayState != "faulted")
            {
                State.SetState("faulted");
                _log.Warn(
                    $"VDD 心跳异常 (faulted={Vdd.IsFaulted}, last_io={Vdd.LastIoMs}ms, " +
                    $"error={Vdd.LastIoError}, reason={Vdd.FaultReason})，准备恢复");
            }

            TryBackgroundRecover("io_fault", resetDisplay: false);
            return;
        }

        if (DisplayTopology.FindParsecDisplayByDevice(State.DeviceName) is null)
        {
            if (State.DisplayState != "lost")
            {
                State.SetState("lost");
                _log.Warn("虚拟屏已从桌面拓扑消失，准备重建");
            }

            TryBackgroundRecover("topology_lost", resetDisplay: true);
        }
    }

    private void TryBackgroundRecover(string reason, bool resetDisplay)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastRecoveryTicks);

        // 失败后指数退避：设备 43/驱动缺失时不要每 500ms 刷一次恢复和日志。
        if (State.DisplayState == "failed" && now - last < 30_000)
        {
            return;
        }

        if (now - last < 5_000)
        {
            return;
        }

        // 不阻塞正在执行的工具；拿不到会话锁就让下一次调用自己走 Ensure。
        if (!Monitor.TryEnter(_gate, 0))
        {
            return;
        }

        Interlocked.Exchange(ref _lastRecoveryTicks, now);
        Interlocked.Exchange(ref _recovering, 1);

        try
        {
            if (_isDisposed() || _effectiveMode == DisplayMode.Physical)
            {
                return;
            }

            State.NoteRecovery(reason);
            _log.Warn($"显示看门狗触发恢复: {reason}");

            try
            {
                if (Vdd.IsFaulted || Vdd.NeedsReopen)
                {
                    State.VddReopenCount++;
                    Vdd.Dispose();

                    if (Vdd.TryOpen(out int openError))
                    {
                        Vdd.StartKeepAlive();
                    }
                    else
                    {
                        _log.Warn($"显示看门狗重开 VDD 失败 (Win32 {openError})");
                    }
                }

                if (resetDisplay)
                {
                    State.VirtualDisplay = null;
                    State.Index = -1;
                    State.DeviceName = string.Empty;
                }

                DisplayInfo display = Ensure();
                _log.Info($"显示看门狗恢复成功: {display}");
            }
            catch (Exception exception)
            {
                State.LastRecoveryError = exception.Message;
                State.SetState(exception is ToolException { Code: "E_VDD_DEVICE" } ? "failed" : "lost");
                _log.Warn($"显示看门狗恢复失败: {exception.Message}");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _recovering, 0);
            Monitor.Exit(_gate);
        }
    }

    /// <summary>
    /// 运行期切换虚拟屏几何。只改本会话自己的 VDD 屏，不动主屏设置。
    /// 失败时保留原几何并返回 E_DISPLAY_MODE，由调用方决定是否重启 daemon。
    /// physical 模式没有可切换的虚拟屏，直接返回当前工作区。
    /// </summary>
    public DisplayInfo Resize(int width, int height, int refresh)
    {
        lock (_gate)
        {
            if (_effectiveMode == DisplayMode.Physical)
            {
                State.SetState("degraded");
                return PublishPhysical();
            }
            DisplayInfo current = Ensure();
            DisplayInfo actual = AdoptOps.OwnDisplay() ?? current;
            int oldWidth = actual.Width;
            int oldHeight = actual.Height;
            int oldRefresh = _refresh;
            int oldX = actual.X;
            int oldY = actual.Y;
            bool oldFallback = State.PositionFallback;

            (int x, int y) = oldFallback
                ? (actual.X, actual.Y)
                : ExpectedPosition();

            State.RequestedWidth = width;
            State.RequestedHeight = height;
            State.SupportedModes = DisplayTopology.EnumerateModes(actual.DeviceName);

            bool applied = TryApplyResize(
                actual.DeviceName, (width, height, refresh), x, y,
                out DisplayInfo? confirmed, out int result, out int applyResult);

            if (!applied)
            {
                (int Width, int Height, int Frequency)? fallback = DisplayTopology.PickFallbackMode(
                    actual.DeviceName, width, height, refresh);

                if (fallback is { } candidate &&
                    TryApplyResize(
                        actual.DeviceName, candidate, x, y,
                        out confirmed, out result, out applyResult))
                {
                    _log.Warn(
                        $"请求模式 {width}×{height}@{refresh} 不可用，已回退到 " +
                        $"{candidate.Width}×{candidate.Height}@{candidate.Frequency}");
                    State.DisplayDegraded = true;
                    width = candidate.Width;
                    height = candidate.Height;
                    refresh = candidate.Frequency;
                }
                else
                {
                    TryRestore(actual.DeviceName, oldWidth, oldHeight, oldRefresh, oldX, oldY);

                    throw new ToolException(
                        "E_DISPLAY_MODE",
                        $"切换虚拟屏到 {width}×{height}@{refresh} 失败，且没有可用回退模式",
                        new JsonObject
                        {
                            ["device"] = actual.DeviceName,
                            ["change_result"] = result,
                            ["apply_result"] = applyResult,
                            ["requested_width"] = width,
                            ["requested_height"] = height,
                            ["supported_modes"] = new JsonArray(
                                State.SupportedModes
                                    .Select(mode => (JsonNode?)JsonValue.Create(mode))
                                    .ToArray()),
                            ["reason"] = "unsupported_mode",
                        },
                        retryable: false,
                        hint: "换一个受 VDD/EDID 支持的分辨率；details.supported_modes 给出候选",
                        stage: "display");
                }
            }
            else
            {
                State.DisplayDegraded = false;
            }

            if (confirmed is null)
            {
                TryRestore(actual.DeviceName, oldWidth, oldHeight, oldRefresh, oldX, oldY);

                throw new ToolException(
                    "E_DISPLAY_MODE",
                    $"虚拟屏未在 3 秒内切到 {width}×{height}@{refresh}，已尝试恢复原几何",
                    new JsonObject
                    {
                        ["device"] = actual.DeviceName,
                        ["requested_width"] = width,
                        ["requested_height"] = height,
                    },
                    retryable: false,
                    hint: "该 VDD/Windows 组合可能不支持该模式；可用原分辨率重试",
                    stage: "display");
            }

            _width = width;
            _height = height;
            _refresh = refresh;
            State.VirtualDisplay = confirmed;
            State.ActualWidth = confirmed.Width;
            State.ActualHeight = confirmed.Height;
            State.PositionFallback = confirmed.X != x || confirmed.Y != y;
            State.SetState(State.DisplayDegraded ? "degraded" : "ready");

            if (State.PositionFallback)
            {
                _log.Warn(
                    $"虚拟屏位置被忽略: expected=({x},{y}) actual=({confirmed.X},{confirmed.Y})，按实际坐标继续");
            }

            Interlocked.Exchange(ref State.LastGeometryCheckTicks, Environment.TickCount64);
            _saveState();
            _log.Info($"虚拟屏几何已切换: {confirmed}");

            return confirmed;
        }
    }

    private static bool TryApplyResize(
        string deviceName, (int Width, int Height, int Frequency) mode, int x, int y,
        out DisplayInfo? confirmed, out int changeResult, out int applyResult)
    {
        changeResult = DisplayTopology.SetModeAndPosition(
            deviceName, mode, (x, y), out applyResult);

        if (changeResult != 0 || applyResult != 0)
        {
            confirmed = null;
            return false;
        }

        confirmed = WaitForGeometry(deviceName, mode.Width, mode.Height, TimeSpan.FromSeconds(3));
        return confirmed is not null;
    }

    private static DisplayInfo? WaitForGeometry(
        string deviceName, int width, int height, TimeSpan timeout)
    {
        DisplayInfo? found = null;

        DisplayTopology.WaitUntil(
            () => (found = DisplayTopology.FindParsecDisplayByDevice(deviceName))
                      is { Attached: true, Width: var w, Height: var h } &&
                  w == width && h == height,
            timeout);

        return found is { Attached: true, Width: var fw, Height: var fh } &&
               fw == width && fh == height
            ? found
            : null;
    }

    private void TryRestore(string deviceName, int width, int height, int refresh, int x, int y)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        try
        {
            _ = DisplayTopology.SetModeAndPosition(
                deviceName, (width, height, refresh), (x, y), out _);

            DisplayInfo? restored = DisplayTopology.FindParsecDisplayByDevice(deviceName);

            if (restored is not null)
            {
                State.VirtualDisplay = restored;
                State.PositionFallback = restored.X != x || restored.Y != y;
            }

            _log.Warn($"已尝试恢复虚拟屏原几何: {width}×{height}@{refresh} at ({x},{y})");
        }
        catch (Exception exception)
        {
            _log.Warn($"恢复原几何失败: {exception.Message}");
        }

        _saveState();
    }

    public void Forget()
    {
        State.Index = -1;
        State.DeviceName = string.Empty;
        State.VirtualDisplay = null;
    }

}
