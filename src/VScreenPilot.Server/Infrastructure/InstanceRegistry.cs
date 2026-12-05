using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VScreenPilot.Platform.Security;
using VScreenPilot.Infrastructure;
using VScreenPilot.Platform.Logging;

namespace VScreenPilot.Server.Infrastructure;

/// <summary>
/// 当前 profile 的活动实例登记。用于“实例已被占用”时给出 pid/cwd/profile，
/// 以及在 --doctor 中列出所有已知实例。主数据是 <c>instances/&lt;profile&gt;.json</c>；
/// 旧 0.1.0 没有 registry 时回退读 state.json。
/// </summary>
internal sealed class InstanceRegistry
{
    public sealed class Entry
    {
        public int Pid { get; set; }
        public string StartedAt { get; set; } = string.Empty;
        public string Cwd { get; set; } = string.Empty;
        public string? Version { get; set; } = string.Empty;
        public string VersionSource { get; set; } = "process";
        public bool Elevated { get; set; }
        public string Profile { get; set; } = "default";
        public string Mutex { get; set; } = string.Empty;
        public string McpPipe { get; set; } = string.Empty;
        public string CtlPipe { get; set; } = string.Empty;
        public string DisplayDevice { get; set; } = string.Empty;
        public bool Ready { get; set; }
        public string LastHeartbeat { get; set; } = string.Empty;
        public int CrashCount { get; set; }
        public string LastError { get; set; } = string.Empty;

        /// <summary>true 表示进程正在退出；registry 保留到进程真正退出或 stale TTL。</summary>
        public bool Stopping { get; set; }
        public string StoppingSince { get; set; } = string.Empty;
        public string LastExit { get; set; } = string.Empty;

        public JsonObject ToJson() => new()
        {
            ["pid"] = Pid,
            ["started_at"] = StartedAt,
            ["cwd"] = Cwd,
            ["version"] = Version,
            ["version_source"] = VersionSource,
            ["elevated"] = Elevated,
            ["profile"] = Profile,
            ["mutex"] = Mutex,
            ["mcp_pipe"] = McpPipe,
            ["ctl_pipe"] = CtlPipe,
            ["display_device"] = DisplayDevice,
            ["ready"] = Ready,
            ["last_heartbeat"] = LastHeartbeat,
            ["crash_count"] = CrashCount,
            ["last_error"] = LastError,
            ["stopping"] = Stopping,
            ["stopping_since"] = StoppingSince,
            ["last_exit"] = LastExit,
        };

        public static Entry? FromJson(JsonNode? node)
        {
            if (node is not JsonObject json)
            {
                return null;
            }

            return new Entry
            {
                Pid = json["pid"]?.GetValue<int>() ?? 0,
                StartedAt = json["started_at"]?.GetValue<string>() ?? string.Empty,
                Cwd = json["cwd"]?.GetValue<string>() ?? string.Empty,
                Version = json["version"]?.GetValue<string>(),
                VersionSource = json["version_source"]?.GetValue<string>() ?? "registry",
                Elevated = json["elevated"]?.GetValue<bool>() ?? false,
                Profile = json["profile"]?.GetValue<string>() ?? "default",
                Mutex = json["mutex"]?.GetValue<string>() ?? string.Empty,
                McpPipe = json["mcp_pipe"]?.GetValue<string>() ?? string.Empty,
                CtlPipe = json["ctl_pipe"]?.GetValue<string>() ?? string.Empty,
                DisplayDevice = json["display_device"]?.GetValue<string>() ?? string.Empty,
                Ready = json["ready"]?.GetValue<bool>() ?? false,
                LastHeartbeat = json["last_heartbeat"]?.GetValue<string>() ?? string.Empty,
                CrashCount = json["crash_count"]?.GetValue<int>() ?? 0,
                LastError = json["last_error"]?.GetValue<string>() ?? string.Empty,
                Stopping = json["stopping"]?.GetValue<bool>() ?? false,
                StoppingSince = json["stopping_since"]?.GetValue<string>() ?? string.Empty,
                LastExit = json["last_exit"]?.GetValue<string>() ?? string.Empty,
            };
        }
    }

    private readonly string? _path;
    private readonly string _profile;

    public InstanceRegistry(string profile)
    {
        _profile = profile;

        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VScreenPilot", "instances");
            Directory.CreateDirectory(directory);
            _path = Path.Combine(directory, $"{profile}.json");
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            _path = null;
        }
    }

    public string? FilePath => _path;

    private static string InstanceDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VScreenPilot", "instances");

    private static string StopIntentPath(string profile) =>
        Path.Combine(InstanceDirectory(), $"{profile}.stop");

    public static void MarkStopIntent(string profile)
    {
        try
        {
            Directory.CreateDirectory(InstanceDirectory());
            File.WriteAllText(StopIntentPath(profile), DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
    }

    public static bool HasStopIntent(string profile)
    {
        try
        {
            return File.Exists(StopIntentPath(profile));
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            return false;
        }
    }

    public static void ClearStopIntent(string profile)
    {
        try
        {
            File.Delete(StopIntentPath(profile));
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
    }

    public Entry? Read()
    {
        Entry? entry = ReadFile(_path);

        if (entry is null)
        {
            entry = ReadStateFallback();
        }

        return entry is not null && IsLive(entry.Pid, entry.StartedAt) ? entry : null;
    }

    /// <summary>读取原始登记（即使进程已死）；用于启动时判断上一次是否异常退出。</summary>
    public Entry? ReadRaw() => ReadFile(_path) ?? ReadStateFallback();

    /// <summary>
    /// 新 daemon 启动时写登记：如果上一次登记进程已不存活，则累计 crash_count 并保留 last_error。
    /// </summary>
    public Entry StartSession(string profile)
    {
        CleanupStaleStopping(profile);
        Entry? previous = ReadRaw();
        Entry entry = Create(profile, ready: false);

        bool previousAlive = previous is not null &&
                             previous.Pid != Environment.ProcessId &&
                             IsLive(previous.Pid, previous.StartedAt);
        entry.CrashCount = NextCrashCount(previous, previousAlive);

        if (previous is not null && entry.CrashCount > 0)
        {
            entry.LastError = previous.LastError;
        }

        Write(entry);
        return entry;
    }

    internal static int NextCrashCount(Entry? previous, bool previousAlive)
    {
        if (previous is null || previous.Pid <= 0 || previousAlive)
        {
            return 0;
        }

        return previous.CrashCount + 1;
    }

    /// <summary>异常退出/清理失败时记录 last_error；下次启动读取。</summary>
    public void RecordError(string message)
    {
        Entry? entry = ReadFile(_path);

        if (entry is null)
        {
            return;
        }

        entry.LastError = message;
        Write(entry);
    }

    public void Write(Entry entry)
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            string temp = $"{_path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, entry.ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception exception)
        {
            // 诊断信息写不进不影响主流程。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
    }

    public void Delete()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            // 只删自己写的登记：旧 daemon 退出与新 daemon 启动交错时，
            // 不能把新实例刚写好的 registry 删掉。
            Entry? entry = ReadFile(_path);

            if (entry is not null && entry.Pid != Environment.ProcessId)
            {
                return;
            }

            File.Delete(_path);
        }
        catch (Exception exception)
        {
            // 忽略。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
    }

    /// <summary>
    /// 清理上次留下的 stopping 登记：pid 已死，或 stopping_since 超过 TTL。
    /// 不能让 E_INSTANCE_BUSY 永久指向一个已经退出的进程。
    /// </summary>
    public static void CleanupStaleStopping(string profile, TimeSpan? ttl = null)
    {
        try
        {
            var registry = new InstanceRegistry(profile);
            Entry? entry = registry.ReadRaw();

            if (entry is null || !entry.Stopping)
            {
                return;
            }

            bool alive = IsLive(entry.Pid, entry.StartedAt);
            TimeSpan maxAge = ttl ?? TimeSpan.FromSeconds(60);
            bool stale = !alive;

            if (alive &&
                DateTimeOffset.TryParse(entry.StoppingSince, out DateTimeOffset since) &&
                DateTimeOffset.UtcNow - since > maxAge)
            {
                stale = true;
            }

            if (!stale || registry._path is null)
            {
                return;
            }

            LogSink.Debug($"清理 stale stopping registry: pid={entry.Pid} alive={alive}");
            File.Delete(registry._path);
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
        }
    }

    public static Entry Create(string profile, bool ready)
    {
        using Process process = Process.GetCurrentProcess();
        string started;

        try
        {
            started = process.StartTime.ToUniversalTime().ToString("O");
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            started = DateTimeOffset.UtcNow.ToString("O");
        }

        return new Entry
        {
            Pid = Environment.ProcessId,
            StartedAt = started,
            Cwd = Environment.CurrentDirectory,
            Version = BuildInfo.Version,
            VersionSource = "process",
            Elevated = Elevation.IsProcessElevated(),
            Profile = profile,
            Mutex = $@"Global\{Profile.MutexName(profile)}",
            McpPipe = PipeNames.Mcp(profile),
            CtlPipe = PipeNames.Ctl(profile),
            Ready = ready,
        };
    }

    public static IReadOnlyList<Entry> ListAll()
    {
        var result = new List<Entry>();

        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VScreenPilot", "instances");

            if (!Directory.Exists(directory))
            {
                return result;
            }

            foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
            {
                Entry? entry = ReadFile(file);

                if (entry is not null && IsLive(entry.Pid, entry.StartedAt))
                {
                    result.Add(entry);
                }
            }
        }
        catch (Exception exception)
        {
            // 诊断失败忽略。
            LogSink.Debug($"忽略异常: {exception.Message}");
        }

        return result;
    }

    /// <summary>
    /// 兼容旧 0.1.0：没有 registry，但可能留下 state.json/state.&lt;profile&gt;.json。
    /// 只用于诊断和“这块屏是否属于别的 live 实例”的判断。
    /// </summary>
    public static IReadOnlyList<Entry> ListStateEntries()
    {
        var result = new List<Entry>();
        string directory = StateDirectory();

        if (!Directory.Exists(directory))
        {
            return result;
        }

        try
        {
            foreach (string path in Directory.EnumerateFiles(directory, "state*.json"))
            {
                Entry? entry = TryReadStateEntry(path);

                if (entry is not null)
                {
                    result.Add(entry);
                }
            }
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
        }

        return result;
    }

    private static string StateDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VScreenPilot");

    private static Entry? TryReadStateEntry(string path)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = document.RootElement;
            int pid = root.TryGetProperty("pid", out JsonElement pidValue)
                ? pidValue.GetInt32()
                : 0;
            string started = root.TryGetProperty("startedAt", out JsonElement startedValue)
                ? startedValue.GetString() ?? string.Empty
                : string.Empty;

            if (!IsLive(pid, started))
            {
                return null;
            }

            string profile = ParseProfile(Path.GetFileName(path));

            return new Entry
            {
                Pid = pid,
                StartedAt = started,
                Profile = profile,
                Mutex = $@"Global\{Profile.MutexName(profile)}",
                DisplayDevice = ParseDisplayDevice(root),
                Version = null,
                VersionSource = "state",
                Ready = false,
            };
        }
        catch (Exception exception)
        {
            // 单个 state 损坏不影响其他。
            LogSink.Debug($"忽略异常: {exception.Message}");
            return null;
        }
    }

    private static string ParseProfile(string file)
    {
        if (string.Equals(file, "state.json", StringComparison.OrdinalIgnoreCase))
        {
            return "default";
        }

        return file.StartsWith("state.", StringComparison.OrdinalIgnoreCase) ? file[6..^5] : "unknown";
    }

    private static string ParseDisplayDevice(JsonElement root) =>
        root.TryGetProperty("display", out JsonElement display) &&
        display.TryGetProperty("device", out JsonElement device)
            ? device.GetString() ?? string.Empty
            : string.Empty;



    private Entry? ReadStateFallback()
    {
        try
        {
            string profile = _profile;
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VScreenPilot",
                Profile.StateFileName(profile));

            if (!File.Exists(path))
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = document.RootElement;

            return new Entry
            {
                Pid = root.TryGetProperty("pid", out JsonElement pid) ? pid.GetInt32() : 0,
                StartedAt = root.TryGetProperty("startedAt", out JsonElement started)
                    ? started.GetString() ?? string.Empty
                    : string.Empty,
                Profile = profile,
                Mutex = $@"Global\{Profile.MutexName(profile)}",
                DisplayDevice = root.TryGetProperty("display", out JsonElement display) &&
                                display.TryGetProperty("device", out JsonElement device)
                    ? device.GetString() ?? string.Empty
                    : string.Empty,
                Ready = false,
                Version = null,
                VersionSource = "state",
            };
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            return null;
        }
    }

    private static Entry? ReadFile(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return Entry.FromJson(JsonNode.Parse(File.ReadAllText(path)));
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            return null;
        }
    }

    private static bool IsLive(int pid, string startedAt)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            bool nameMatches = string.Equals(
                process.ProcessName, "VScreenPilot", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(startedAt) ||
                !DateTimeOffset.TryParse(startedAt, out DateTimeOffset expected))
            {
                return nameMatches;
            }

            // 以启动时间为准，覆盖 dotnet 运行/改过 exe 的情况，避免 PID 复用后误认。
            return Math.Abs(
                (process.StartTime.ToUniversalTime() - expected.UtcDateTime).TotalSeconds) <= 5;
        }
        catch (Exception exception)
        {
            LogSink.Debug($"忽略异常: {exception.Message}");
            return false;
        }
    }
}
