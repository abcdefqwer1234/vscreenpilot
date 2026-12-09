using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using VScreenPilot.Composition;
using VScreenPilot.Infrastructure;
using VScreenPilot.Server.Infrastructure;
using VScreenPilot.Ipc;
using VScreenPilot.Mcp;
using VScreenPilot.Options;
using VScreenPilot.Session;
using VScreenPilot.Services;
using VScreenPilot.Platform.Processes;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Composition;

/// <summary>ServerHost 依赖的资源。</summary>
internal sealed record ServerHostResources(
    SessionManager Session,
    LogRing Log,
    TraceLog? Trace,
    InstanceRegistry Registry,
    JobObject Job,
    MutexGuard Mutex);

/// <summary>ServerHost 的运行选项。</summary>
internal sealed record ServerHostSettings(
    bool AllowScript, ManualResetEventSlim? Stop = null, bool ReadOnly = false);

/// <summary>
/// 单一宿主：持有会话、控制管道、MCP 管道与实例注册表，负责启动顺序、
/// 预热、父进程监听、信号处理、空闲退出与关闭顺序。
/// </summary>
internal sealed class ServerHost : IDisposable
{
    private delegate bool ConsoleCtrlHandler(uint ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(
        ConsoleCtrlHandler handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    private readonly SessionManager _session;
    private readonly LogRing _log;
    private readonly TraceLog? _trace;
    private readonly InstanceRegistry _registry;
    private readonly JobObject _job;
    private readonly MutexGuard _mutex;
    private readonly bool _allowScript;
    private readonly bool _readOnly;
    private readonly ControlServer _control;
    private readonly PipeHost _pipeHost;
    private ConsoleCtrlHandler? _ctrlHandler;
    private readonly ManualResetEventSlim? _stop;
    private Timer? _heartbeat;
    private int _shutdownStarted;
    private int _exitDone;
    private long _hostExitAtTicks;

    public ServerHost(ServerHostResources resources, ServerHostSettings settings)
    {
        SessionManager session = resources.Session;
        LogRing log = resources.Log;
        InstanceRegistry registry = resources.Registry;

        _stop = settings.Stop;
        _session = session;
        _log = log;
        _trace = resources.Trace;
        _registry = registry;
        _job = resources.Job;
        _mutex = resources.Mutex;
        _allowScript = settings.AllowScript;
        _readOnly = settings.ReadOnly;
        var facade = new SessionFacade(session);
        _control = new ControlServer(
            facade, facade, log, registry, session.ProfileName, Shutdown, NoteHostExit);
        _pipeHost = new PipeHost(session, log, resources.Trace!, session.ProfileName, _readOnly);
    }

    public void Dispose()
    {
        StartExitWatchdog();
        _heartbeat?.Dispose();
        _heartbeat = null;
        _pipeHost.Dispose();
        _control.Dispose();
        _session.Dispose();
        _registry.Delete();
    }

    /// <summary>正常 EOF/空闲退出也要有硬上限：清理卡住时不能把进程永久留住。</summary>
    private void StartExitWatchdog()
    {
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(6000);
            ForceExit("exit_watchdog");
        })
        {
            IsBackground = true,
            Name = "VspExitWatchdog",
        };
        watchdog.Start();
    }

    private void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
        {
            return;
        }

        // 先写 stopping：即使清理卡死，CLI 也能识别真实 owner，而不是“活着但无 registry”。
        MarkStopping();

        // 独立 watchdog：清理路径可能卡在 UIA COM、窗口归位或驱动 IOCTL 上。
        // 5 秒后无条件退出，保证 stop 不会因为某个 Dispose 无界等待而失效。
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(5000);
            ForceExit("watchdog");
        })
        {
            IsBackground = true,
            Name = "VspShutdownWatchdog",
        };
        watchdog.Start();

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                _heartbeat?.Dispose();
                _heartbeat = null;
                _pipeHost.Dispose();
                _control.Dispose();
                _session.Dispose();
            }
            catch (Exception exception)
            {
                _log.Warn($"关闭清理失败，交由 watchdog 退出: {exception.Message}");
            }
            finally
            {
                ForceExit("clean");
            }
        });
    }

    private void MarkStopping()
    {
        try
        {
            InstanceRegistry.Entry? entry = _registry.ReadRaw();

            if (entry is null || entry.Pid != Environment.ProcessId)
            {
                entry = InstanceRegistry.Create(_session.ProfileName, ready: false);
            }

            entry.Pid = Environment.ProcessId;
            entry.Ready = false;
            entry.Stopping = true;
            entry.StoppingSince = DateTimeOffset.UtcNow.ToString("O");
            entry.LastExit = "stopping";
            _registry.Write(entry);
        }
        catch (Exception exception)
        {
            _log.Warn($"写入 stopping registry 失败: {exception.Message}");
        }
    }

    private void ForceExit(string reason)
    {
        if (Interlocked.Exchange(ref _exitDone, 1) != 0)
        {
            return;
        }

        try
        {
            InstanceRegistry.Entry? entry = _registry.ReadRaw();

            if (entry is not null && entry.Pid == Environment.ProcessId)
            {
                entry.Stopping = false;
                entry.Ready = false;
                entry.LastExit = reason;
                _registry.Write(entry);
            }

            // watchdog 退出保留一条“已死”的 registry，供下一次启动看到 last_exit；
            // 正常退出则删除，避免诊断把死实例当成残留。
            if (reason is not ("watchdog" or "exit_watchdog"))
            {
                _registry.Delete();
            }
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
        }

        Environment.Exit(0);
    }

    public int Run(InstanceRegistry.Entry entry, string[] args)
    {
        StartServices(entry);
        WatchParent(args);
        StartWarmup(entry);
        RegisterExitHandlers();

        PosixSignalRegistration? sigterm = TryRegisterSigterm();

        try
        {
            return RunServer();
        }
        finally
        {
            StartExitWatchdog();
            sigterm?.Dispose();
            _pipeHost.Dispose();
            _control.Dispose();
            _session.Dispose();
            _registry.Delete();
            _job.Dispose();
            _mutex.Dispose();
            _trace?.Dispose();
            _log.Dispose();
        }
    }

    private void StartServices(InstanceRegistry.Entry entry)
    {
        _control.Start();
        _pipeHost.Start();

        entry.Ready = true;
        entry.DisplayDevice = _session.VirtualDisplay?.DeviceName ?? string.Empty;
        entry.LastHeartbeat = DateTimeOffset.UtcNow.ToString("O");
        _registry.Write(entry);

        _heartbeat = new Timer(_ =>
        {
            try
            {
                entry.LastHeartbeat = DateTimeOffset.UtcNow.ToString("O");
                _registry.Write(entry);
            }
            catch (Exception exception)
            {
                _log.Warn($"heartbeat 写入失败: {exception.Message}");
            }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void WatchParent(string[] args)
    {
        int? parentPid = GetParentPid(args);

        if (parentPid is null)
        {
            return;
        }

        ParentProcessWatcher.Start(
            parentPid.Value, _session, _log, () => _pipeHost.ActiveClients > 0);
    }

    private void RegisterExitHandlers()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeProcessResources();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Shutdown();
        };

        _ctrlHandler = _ =>
        {
            Shutdown();
            return true;
        };
        SetConsoleCtrlHandler(_ctrlHandler, true);
    }

    private PosixSignalRegistration? TryRegisterSigterm()
    {
        try
        {
            return PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                Shutdown();
            });
        }
        catch (PlatformNotSupportedException exception)
        {
            // Windows 上部分场景不支持，忽略。
            LogSink.Debug($"忽略异常: {exception.Message}");
            return null;
        }
    }

    private void DisposeProcessResources()
    {
        if (Volatile.Read(ref _shutdownStarted) != 0)
        {
            // 已进入 Shutdown：不要再次同步 Dispose，否则 ProcessExit 会被卡死。
            return;
        }

        _pipeHost.Dispose();
        _control.Dispose();
        _session.Dispose();
        _registry.Delete();
        _log.Dispose();
    }

    private int RunServer()
    {
        var server = new McpTransport(new McpTransportOptions
        {
            Services = ToolServices.Create(_session),
            Runtime = new McpRuntime(_session),
            Control = new SessionExecutionControl(_session),
            Scheduler = _session.Scheduler,
            Log = _log,
            Trace = _trace,
            ReadOnly = _readOnly,
        });
        int exitCode = server.RunAsync().GetAwaiter().GetResult();

        WaitForIdleExit();
        return exitCode;
    }

    private void StartWarmup(InstanceRegistry.Entry entry)
    {
        // 启动时后台预热虚拟屏：把不可避免的第一次黑屏挪到客户端启动阶段。
        if (Environment.GetEnvironmentVariable("VSP_NO_WARMUP") == "1")
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _session.EnsureEnvironment();
                _session.LifecycleOps.TrimIdleMemory("startup_warm");
                entry.DisplayDevice = _session.VirtualDisplay?.DeviceName ?? string.Empty;
                _registry.Write(entry);
                _log.Info("虚拟屏预热完成");
            }
            catch (Exception exception)
            {
                _log.Warn($"虚拟屏预热失败，将在首次使用时重试: {exception.Message}");
            }
        });
    }

    /// <summary>没有活跃客户端时按 VSP_DAEMON_IDLE_MS 退出；0 表示立即退出。</summary>
    private void WaitForIdleExit()
    {
        int idleMs = ResolveDaemonIdleMs();
        int hostExitMs = ResolveHostExitGraceMs();
        DateTime? idleSince = null;

        while (true)
        {
            int active = _pipeHost.ActiveClients;

            if (active > 0)
            {
                idleSince = null;
                ClearHostExit();
            }
            else if (idleMs == 0)
            {
                return;
            }
            else
            {
                idleSince ??= DateTime.UtcNow;
                int graceMs = HasHostExit ? Math.Min(idleMs, hostExitMs) : idleMs;

                if (graceMs == 0 ||
                    DateTime.UtcNow - idleSince.Value >= TimeSpan.FromMilliseconds(graceMs))
                {
                    return;
                }
            }

            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// 独立 daemon 模式：acquire 互斥体 → 建会话/注册表 → 起控制与 MCP 管道 →
    /// 按 VSP_DAEMON_IDLE_MS（首次 10s 宽限）退出。由 `--daemon` 与自动 spawn 共用。
    /// </summary>
    public static int RunDaemon(string profile, LogRing log, bool allowScript)
    {
        var mutex = new MutexGuard();

        if (!mutex.TryAcquire(Profile.MutexName(profile), out string? error))
        {
            log.Warn($"独立 daemon 无法启动: {error}");
            Console.Error.WriteLine($"VScreenPilot: 独立 daemon 无法启动 ({error})");
            mutex.Dispose();
            return 3;
        }

        InstanceRegistry.ClearStopIntent(profile);

        var job = new JobObject();
        var stateStore = new StateStore(log);
        var session = new SessionManager(log, stateStore, job, allowScript);
        SessionWiring.Wire(session, log);
        var trace = new TraceLog();
        var registry = new InstanceRegistry(profile);
        InstanceRegistry.Entry entry = registry.StartSession(profile);

        // daemon 不占用 stdio，用一个停止信号驱动退出。
        var stop = new ManualResetEventSlim(false);

        try
        {
            using var host = new ServerHost(
                new ServerHostResources(session, log, trace, registry, job, mutex),
                new ServerHostSettings(
                    allowScript,
                    stop,
                    ReadOnly: EnvFlags.IsTruthy(Environment.GetEnvironmentVariable("VSP_READ_ONLY"))));

            DaemonHostLoop.RegisterStopSignal(stop);

            if (allowScript)
            {
                log.Warn("独立 daemon 已启用 run_script（--allow-script/VSP_ALLOW_SCRIPT）");
            }

            host.StartDaemonPipes(entry, profile);
            host.WarmUp(entry, "daemon_warm", "独立 daemon ");

            log.Info($"独立 daemon 已启动 profile={profile} clients={host.ActiveClients}");

            return DaemonHostLoop.Run(host, stop, log);
        }
        catch (Exception exception)
        {
            log.Warn($"独立 daemon 清理失败: {exception.Message}");
            registry.RecordError(exception.Message);
            return 1;
        }
        finally
        {
            trace.Dispose();
            job.Dispose();
            mutex.Dispose();
        }
    }

    private void StartDaemonPipes(InstanceRegistry.Entry entry, string profile)
    {
        _control.Start();
        _pipeHost.Start();
        entry.Ready = true;
        entry.DisplayDevice = _session.VirtualDisplay?.DeviceName ?? string.Empty;
        _registry.Write(entry);
    }

    internal int ActiveClients => _pipeHost.ActiveClients;

    internal bool HasHostExit => Volatile.Read(ref _hostExitAtTicks) != 0;

    internal void MarkHostExit() =>
        Interlocked.Exchange(ref _hostExitAtTicks, DateTime.UtcNow.Ticks);

    internal void ClearHostExit() =>
        Interlocked.Exchange(ref _hostExitAtTicks, 0);

    /// <summary>
    /// proxy 在 stdin EOF 时上报“宿主已退出”。只有最后一个 MCP 客户端才能触发
    /// 5 秒快速清理；其他客户端仍连接时忽略，避免一方退出影响另一方。
    /// </summary>
    internal bool NoteHostExit(string clientId, int proxyPid)
    {
        ClientContext? client = _session.Clients.All.FirstOrDefault(item =>
            string.Equals(item.Id, clientId, StringComparison.Ordinal) &&
            (proxyPid <= 0 || item.ProxyPid == proxyPid));

        if (client is null)
        {
            _log.Warn($"忽略 host-exit：client_id={clientId} proxy_pid={proxyPid} 未注册");
            return false;
        }

        if (ActiveClients > 1)
        {
            ClearHostExit();
            return false;
        }

        MarkHostExit();
        _log.Info($"收到 host-exit：client_id={clientId}，最后一个客户端断开后快速清理");
        return true;
    }

    internal void WarmUp(InstanceRegistry.Entry entry, string reason, string prefix)
    {
        if (Environment.GetEnvironmentVariable("VSP_NO_WARMUP") == "1")
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _session.EnsureEnvironment();
                _session.LifecycleOps.TrimIdleMemory(reason);
                entry.DisplayDevice = _session.VirtualDisplay?.DeviceName ?? string.Empty;
                _registry.Write(entry);
                _log.Info($"{prefix}虚拟屏预热完成");
            }
            catch (Exception exception)
            {
                _log.Warn($"{prefix}预热失败，将在首次使用时重试: {exception.Message}");
            }
        });
    }

    private static int? GetParentPid(string[] args)
    {
        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];

            if (arg.StartsWith("--parent-pid=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(arg["--parent-pid=".Length..], out int inline))
            {
                return inline > 0 ? inline : null;
            }

            if (string.Equals(arg, "--parent-pid", StringComparison.OrdinalIgnoreCase) &&
                index + 1 < args.Length &&
                int.TryParse(args[index + 1], out int value))
            {
                return value > 0 ? value : null;
            }
        }

        return null;
    }

    private static int ResolveDaemonIdleMs()
    {
        string? raw = Environment.GetEnvironmentVariable("VSP_DAEMON_IDLE_MS");

        if (int.TryParse(raw, out int value) && value >= 0)
        {
            return value;
        }

        return 300_000;
    }

    private static int ResolveHostExitGraceMs()
    {
        string? raw = Environment.GetEnvironmentVariable("VSP_HOST_EXIT_GRACE_MS");

        return int.TryParse(raw, out int value) && value is >= 0 and <= 60_000
            ? value
            : 5_000;
    }
}
