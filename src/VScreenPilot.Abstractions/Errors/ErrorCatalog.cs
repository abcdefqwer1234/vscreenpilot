using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace VScreenPilot.Errors;

internal sealed record ErrorInfo(
    string Code,
    bool Retryable,
    string Stage,
    string Hint,
    string Summary,
    bool AutoRetry = false);

/// <summary>
/// 所有对外错误码的唯一事实来源。新增错误码必须同时登记在这里和 docs/errors.md；
/// 单元测试会检查两者一致，避免“错误码散落在业务里、客户端无法依赖”。
/// </summary>
internal static class ErrorCatalog
{
    public static readonly IReadOnlyDictionary<string, ErrorInfo> All =
        new Dictionary<string, ErrorInfo>(StringComparer.Ordinal)
        {
            ["E_INVALID_ARG"] = new("E_INVALID_ARG", false, "validate",
                "检查参数类型/范围；每个工具的错误详情里会给出 field 与 expected", "参数不合法"),
            ["E_UNKNOWN_TOOL"] = new("E_UNKNOWN_TOOL", false, "validate",
                "工具名不在 tools/list 中；先列出工具并检查拼写（区分大小写）", "未知工具"),
            ["E_OUT_OF_BOUNDS"] = new("E_OUT_OF_BOUNDS", false, "validate",
                "坐标必须位于本会话虚拟屏矩形内；先调用 get_environment 读取 bounds", "坐标越界"),
            ["E_FOREIGN_WINDOW"] = new("E_FOREIGN_WINDOW", false, "validate",
                "目标是本会话未接管的窗口；先用 launch_or_place_app 接管", "外来窗口"),
            ["E_NO_TARGET"] = new("E_NO_TARGET", true, "resolve",
                "没有存活的目标应用；先 launch_or_place_app 或检查目标是否已退出", "无目标应用"),
            ["E_WINDOW_NOT_FOUND"] = new("E_WINDOW_NOT_FOUND", true, "resolve",
                "按标题没有找到窗口；改用 path 启动，或先确认窗口已出现", "窗口不存在"),
            ["E_WINDOW_TIMEOUT"] = new("E_WINDOW_TIMEOUT", true, "launch",
                "应用启动较慢；提高 wait_ms，或检查是否有模态对话框挡住主窗口", "等待窗口超时"),
            ["E_WINDOW_AMBIGUOUS"] = new("E_WINDOW_AMBIGUOUS", false, "resolve",
                "多个窗口匹配；用 pid 参数精确指定（details.windows 给出候选）", "窗口歧义"),
            ["E_ELEMENT_NOT_FOUND"] = new("E_ELEMENT_NOT_FOUND", true, "uia",
                "控件可能尚未出现；用 wait_for(element) 或放宽 name_match=contains", "控件不存在"),
            ["E_ELEMENT_STALE"] = new("E_ELEMENT_STALE", true, "uia",
                "元素已失效；重新 snapshot/find_element 获取新的 ref", "元素已失效"),
            ["E_STALE_SNAPSHOT"] = new("E_STALE_SNAPSHOT", true, "snapshot",
                "snapshot_id 已过期；重新调用 snapshot 并只使用新返回的 ref", "快照已过期"),
            ["E_PATTERN_UNSUPPORTED"] = new("E_PATTERN_UNSUPPORTED", false, "uia",
                "该控件不支持所选 pattern；尝试 pattern=default，或改用 click/keyboard", "控件不支持该模式"),
            ["E_NEEDS_HUMAN"] = new("E_NEEDS_HUMAN", false, "uia",
                "该控件无法可靠自动化；按 details.element 定位后人工处理，不要自动重试", "需要人工处理"),
            ["E_VERIFY_FAILED"] = new("E_VERIFY_FAILED", false, "verify",
                "写入后回读与期望不一致；查看 details.expected/observed，确认焦点与控件状态后再重试；表格数据改用 read_table/ValuePattern，不要依赖 Ctrl+A/C", "写入未通过校验"),
            ["E_BLOCKED"] = new("E_BLOCKED", false, "dialog",
                "目标窗口被模态对话框禁用；先处理 details.dialogs，或显式操作该对话框", "目标被对话框阻塞"),
            ["E_DESTRUCTIVE_REQUIRED"] = new("E_DESTRUCTIVE_REQUIRED", false, "validate",
                "写入会覆盖非空内容；确需覆盖时传 allow_destructive=true", "需要破坏性写入确认"),
            ["E_INPUT_LEASE_CONFLICT"] = new("E_INPUT_LEASE_CONFLICT", true, "lease",
                "另一个客户端持有不同目标的输入租约；稍后重试，或确认后 force=true 抢占", "输入租约冲突"),
            ["E_DESTRUCTIVE_TARGET"] = new("E_DESTRUCTIVE_TARGET", false, "security",
                "点击命中了关闭/删除/清空类控件；确认后传 allow_destructive=true，或改用 select_tab/close_tab", "命中破坏性控件"),
            ["E_ELEMENT_AMBIGUOUS"] = new("E_ELEMENT_AMBIGUOUS", true, "uia",
                "多个控件同名；用 index 指定目标，或改用 automation_id/within 收窄", "控件歧义"),
            ["E_DATA_LOSS_REQUIRED"] = new("E_DATA_LOSS_REQUIRED", false, "release",
                "release 会丢弃未保存内容；先保存，确认后传 allow_data_loss=true", "需要数据丢失确认"),
            ["E_FOCUS"] = new("E_FOCUS", true, "focus",
                "目标未在前台；先用 click(keep_foreground=true) 激活，或检查是否有模态框", "无法获得前台"),
            ["E_FOCUS_OWNED"] = new("E_FOCUS_OWNED", true, "focus",
                "另一个 profile 持有输入租约；稍后重试或开启串行执行", "输入租约被占用"),
            ["E_SCREEN_LEASED"] = new("E_SCREEN_LEASED", true, "lease",
                "另一个客户端持有屏幕租约；等待其 release_environment 或空闲超时后重试", "屏幕租约被占用"),
            ["E_APP_OWNED"] = new("E_APP_OWNED", true, "app",
                "窗口属于另一个 MCP 客户端；让该客户端释放，或为当前客户端启动独立实例", "应用属于其他客户端"),
            ["E_FOCUS_LOST"] = new("E_FOCUS_LOST", true, "focus",
                "输入过程中前台被抢走；重试，或检查用户是否正在操作桌面", "输入中丢失前台"),
            ["E_NO_INTERACTIVE_DESKTOP"] = new("E_NO_INTERACTIVE_DESKTOP", true, "desktop",
                "当前处于锁屏/UAC 安全桌面；等待用户返回普通桌面后重试（服务端会自动探测）", "没有交互桌面"),
            ["E_UIPI"] = new("E_UIPI", false, "input",
                "目标以更高完整性级别运行；以相同权限运行，或改用 UIA 语义操作", "被 UIPI 拦截"),
            ["E_ELEVATION_REQUIRED"] = new("E_ELEVATION_REQUIRED", false, "security",
                "目标进程完整性级别高于服务端；以相同权限运行服务端，本工具不会自动提权", "目标需要更高权限"),
            ["E_SECURITY_BLOCKED"] = new("E_SECURITY_BLOCKED", false, "security",
                "密码控件禁止读取/复制；只确认存在，不读取内容", "安全限制"),
            ["E_INPUT"] = new("E_INPUT", true, "input",
                "输入未完整注入；检查前台窗口、输入法和目标是否禁用输入", "输入失败"),
            ["E_INPUT_UNSUPPORTED"] = new("E_INPUT_UNSUPPORTED", false, "input",
                "该窗口忽略窗口消息；改用 channel=input 或 CDP/OCR 通道", "输入通道不支持"),
            ["E_SYSTEM_KEY_BLOCKED"] = new("E_SYSTEM_KEY_BLOCKED", false, "input",
                "系统级组合会作用于用户桌面；确需发送时传 allow_system_keys=true", "系统键被拒绝"),
            ["E_APP_GONE"] = new("E_APP_GONE", true, "app",
                "目标进程已退出；重新 launch_or_place_app", "目标进程已退出"),
            ["E_DRIVER_OPEN"] = new("E_DRIVER_OPEN", false, "display",
                "Parsec VDD 设备打不开；运行 --doctor 查看 driver.open/open_error", "驱动设备打开失败"),
            ["E_DRIVER"] = new("E_DRIVER", true, "display",
                "驱动 IOCTL 失败；重新插拔虚拟屏或重启服务端", "驱动调用失败", AutoRetry: true),
            ["E_DISPLAY_LOST"] = new("E_DISPLAY_LOST", true, "display",
                "显示拓扑已消失，正在重建；等待 retry_after_ms，或显式切换 VSP_DISPLAY_MODE=physical", "虚拟屏丢失", AutoRetry: true),
            ["E_VDD_DEVICE"] = new("E_VDD_DEVICE", false, "display",
                "VDD 设备处于 PnP 问题状态；按 details.pnp_problem_code 处置，43 用 --recover-display", "VDD 设备故障"),
            ["E_VDD_IO"] = new("E_VDD_IO", true, "display",
                "VDD IOCTL 超时/被取消；稍后重试，多次失败用 --recover-display", "VDD IOCTL 超时", AutoRetry: true),
            ["E_VDD_NOT_MOUNTED"] = new("E_VDD_NOT_MOUNTED", false, "display",
                "VDD 设备正常但当前没有 monitor；挂载虚拟屏或使用 physical 模式", "虚拟屏未挂载"),
            ["E_VDD_OPEN"] = new("E_VDD_OPEN", false, "display",
                "VDD 控制句柄打不开；检查设备状态与权限", "VDD 设备打不开"),
            ["E_VDD_RECOVERY_REQUIRED"] = new("E_VDD_RECOVERY_REQUIRED", false, "display",
                "所有恢复阶梯均失败；运行 --recover-display 或重启系统", "VDD 需要显式恢复"),
            ["E_DAEMON_STOP_TIMEOUT"] = new("E_DAEMON_STOP_TIMEOUT", true, "daemon",
                "停止等待超时；重试或使用 --cli stop --force；不要自动重复 stop", "daemon 停止超时"),
            ["E_NO_WINDOW"] = new("E_NO_WINDOW", false, "launch",
                "目标进程没有可见窗口；查看 details.candidate_windows，或调整 on_no_window", "没有可见窗口"),
            ["E_DISPLAY"] = new("E_DISPLAY", true, "display",
                "显示拓扑操作失败；检查是否有其他显示管理软件占用", "显示操作失败"),
            ["E_TIMEOUT"] = new("E_TIMEOUT", true, "tool",
                "操作超时；可重试；若持续超时，先保存再 release_environment{on_dirty:\"force\",allow_data_loss:true} 重置会话",
                "操作超时"),
            ["E_BUSY"] = new("E_BUSY", true, "gate",
                "另一项写操作正在进行；按 retry_after_ms 重试，只读观察不需要重试", "资源忙"),
            ["E_RATE_LIMITED"] = new("E_RATE_LIMITED", true, "rate",
                "请求速率超过限制；按 retry_after_ms 退避后重试", "请求过于频繁"),
            ["E_CANCELLED"] = new("E_CANCELLED", false, "tool",
                "请求已取消；不要自动重试", "请求已取消"),
            ["E_IO"] = new("E_IO", true, "io",
                "文件写入失败；检查路径权限与是否已存在同名文件", "IO 失败"),
            ["E_UNSUPPORTED_IMAGE"] = new("E_UNSUPPORTED_IMAGE", false, "perception",
                "只支持 8-bit 非隔行 RGBA/RGB PNG，且不超过 16M 像素", "图片格式不支持"),
            ["E_NO_BASELINE"] = new("E_NO_BASELINE", false, "verify",
                "基线区域与请求区域不一致；先对同一区域 capture_screen，或改传 baseline_frame_id", "没有可用基线"),
            ["E_DISABLED"] = new("E_DISABLED", false, "script",
                "该能力默认关闭；需要显式 --allow-script 或对应 capability", "能力未启用"),
            ["E_READ_ONLY"] = new("E_READ_ONLY", false, "policy",
                "服务端以 --read-only/VSP_READ_ONLY=1 启动；只允许观察与断言，写操作需重启为可写会话", "只读会话"),
            ["E_VALUE_UNREADABLE"] = new("E_VALUE_UNREADABLE", true, "read",
                "所有值读取来源（UIA/MSAA/Win32/剪贴板）都为空；改用 read_element(allow_clipboard=true) 或 read_property_grid", "值不可读"),
            ["E_OCR_ENGINE_MISSING"] = new("E_OCR_ENGINE_MISSING", false, "ocr",
                "逐字 OCR 需要外部高精度引擎；当前只有 Windows OCR，不会输出误导性的低置信度文本", "OCR 引擎缺失"),
            ["E_APP_OWNER_LOST"] = new("E_APP_OWNER_LOST", true, "ownership",
                "应用已被其他客户端接管；重新 attach/takeover 后再操作", "所有权已丢失"),
            ["E_DAEMON_DOWN"] = new("E_DAEMON_DOWN", true, "daemon",
                "daemon 不可用；前端会保留 tools/list 并自动重启，稍后重试", "daemon 不可用", AutoRetry: true),
            ["E_DAEMON_STARTING"] = new("E_DAEMON_STARTING", true, "daemon",
                "daemon 正在启动；先查 status，等待握手完成后重试", "daemon 启动中", AutoRetry: true),
            ["E_NOT_SUPPORTED"] = new("E_NOT_SUPPORTED", false, "tool",
                "当前平台/应用不支持该操作", "不支持"),
            ["E_CLIPBOARD_UNSAFE"] = new("E_CLIPBOARD_UNSAFE", false, "input",
                "剪贴板含图片/文件，写文本会永久清空；改用 channel=auto/keys，或先备份剪贴板", "剪贴板不安全"),
            ["E_APP_EXITED"] = new("E_APP_EXITED", true, "app",
                "目标进程已退出；重新 launch_or_place_app", "应用已退出"),
            ["E_APP_NOT_ALLOWED"] = new("E_APP_NOT_ALLOWED", false, "launch",
                "路径不在 VSP_APP_ALLOWLIST 允许的目录内；调整白名单或换可执行文件", "应用不在白名单"),
            ["E_APP_START"] = new("E_APP_START", false, "launch",
                "可执行文件不存在或无法启动；检查 path 与权限", "应用启动失败"),
            ["E_DISPLAY_ADD"] = new("E_DISPLAY_ADD", true, "display",
                "VDD 添加显示器失败；检查驱动状态与是否达到显示上限", "添加虚拟屏失败"),
            ["E_DISPLAY_MODE"] = new("E_DISPLAY_MODE", true, "display",
                "设置分辨率/位置失败；换一个分辨率或先摘除其他虚拟屏", "设置显示模式失败"),
            ["E_ELEMENT_DISABLED"] = new("E_ELEMENT_DISABLED", false, "uia",
                "控件当前被禁用；先完成前置步骤或等待其启用", "控件已禁用"),
            ["E_ELEMENT_OFFSCREEN"] = new("E_ELEMENT_OFFSCREEN", true, "uia",
                "控件在可视区外；先滚动到可见位置再操作", "控件不在可视区"),
            ["E_ELEMENT_READONLY"] = new("E_ELEMENT_READONLY", false, "uia",
                "控件只读；改用键盘或应用提供的编辑入口", "控件只读"),
            ["E_MULTIPLE_MATCHES"] = new("E_MULTIPLE_MATCHES", false, "perception",
                "模板命中多个位置；加 region 缩小范围或设 require_unique=false", "模板多重命中"),
            ["E_NEW_INSTANCE_UNSUPPORTED"] = new("E_NEW_INSTANCE_UNSUPPORTED", false, "launch",
                "该应用不支持强制新实例；改用 pid 接管或接受复用窗口", "不支持新实例"),
            ["E_NO_MATCH"] = new("E_NO_MATCH", true, "perception",
                "模板/颜色没有命中；放宽阈值或换 region", "未找到匹配"),
            ["E_ORPHAN_DISPLAY"] = new("E_ORPHAN_DISPLAY", true, "display",
                "存在未归属的虚拟屏且无历史记录；先人工确认并摘除，或用 --profile 隔离", "孤儿虚拟屏"),
            ["E_RELEASED"] = new("E_RELEASED", false, "session",
                "会话已释放；重新启动服务端或新建 profile", "会话已释放"),
            ["E_SCRIPT"] = new("E_SCRIPT", false, "script",
                "脚本执行失败；检查 PowerShell 语法与退出码", "脚本执行失败"),
            ["E_TARGET_OFFSCREEN"] = new("E_TARGET_OFFSCREEN", true, "window",
                "目标窗口不在虚拟屏内；先 launch_or_place_app 归位", "目标窗口不在虚拟屏"),
            ["E_UIA"] = new("E_UIA", true, "uia",
                "UIA provider 调用失败；重试或改用 channel=input", "UIA 调用失败"),
            ["E_INTERNAL"] = new("E_INTERNAL", false, "internal",
                "内部错误；用 get_log 读取最近错误，并附上 stage 反馈", "内部错误"),
        };

    public static ErrorInfo Get(string code) =>
        All.TryGetValue(code, out ErrorInfo? info)
            ? info
            : new ErrorInfo(code, false, "unknown", "未知错误码；用 get_log 读取详情", code);

    /// <summary>
    /// 把未包装异常映射成可操作错误：AggregateException 取内层，COM/Win32 映射到稳定错误码。
    /// 业务代码应尽量直接抛 ToolException；这里是最后一道兜底。
    /// </summary>
    public static ToolException Normalize(Exception exception, string stage = "internal")
    {
        if (exception is ToolException known)
        {
            return known;
        }

        if (exception is AggregateException aggregate &&
            aggregate.InnerExceptions.Count == 1)
        {
            return Normalize(aggregate.InnerExceptions[0], stage);
        }

        if (exception is COMException com)
        {
            string code = com.HResult switch
            {
                unchecked((int)0x80070003) or unchecked((int)0x80004005) => "E_APP_GONE",
                unchecked((int)0x80070005) => "E_UIPI",
                unchecked((int)0x80131505) => "E_TIMEOUT",
                _ => "E_INTERNAL",
            };

            var info = Get(code);
            return new ToolException(
                code,
                com.Message,
                new JsonObject { ["hresult"] = $"0x{com.HResult:X8}" },
                info.Retryable,
                info.Hint,
                stage);
        }

        if (exception is OperationCanceledException)
        {
            var info = Get("E_CANCELLED");
            return new ToolException("E_CANCELLED", "请求已取消", retryable: false,
                hint: info.Hint, stage: stage);
        }

        if (exception is UnauthorizedAccessException)
        {
            var info = Get("E_IO");
            return new ToolException("E_IO", exception.Message, retryable: false,
                hint: info.Hint, stage: stage);
        }

        if (exception is System.ComponentModel.Win32Exception win32)
        {
            // 常见启动/窗口系统错误：提权、拒绝访问、找不到文件、可执行格式错误。
            string code = win32.NativeErrorCode switch
            {
                740 or 5 => "E_ELEVATION_REQUIRED",
                2 or 3 => "E_APP_START",
                193 => "E_APP_START",
                _ => "E_INTERNAL",
            };

            if (code != "E_INTERNAL")
            {
                var info = Get(code);
                return new ToolException(
                    code,
                    win32.Message,
                    new JsonObject { ["win32_error"] = win32.NativeErrorCode },
                    info.Retryable,
                    info.Hint,
                    stage);
            }
        }

        var fallback = Get("E_INTERNAL");
        return new ToolException(
            "E_INTERNAL",
            exception.Message,
            new JsonObject { ["exception"] = exception.GetType().Name },
            fallback.Retryable,
            fallback.Hint,
            stage);
    }
}
