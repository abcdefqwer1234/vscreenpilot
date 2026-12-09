# Changelog

## 0.6.1 — 2026-12-09（写入中显示失效保护）

### Fixed

- 键盘写入过程中虚拟屏失效时立即停止后续按键，返回 `E_VDD_RECOVERY_REQUIRED`，避免 `set_element_value` / `type_text` 留下半截输入；错误 details 附带 `display_state`、`typed`、`chunks`。
- `type_text` 的未验证分块路径与已验证路径共用同一显示健康检查。

### Changed

- 键盘写入回读失败时，warning 附带 `display_state`，便于区分输入层问题与 VDD 故障。

### Docs

- `docs/errors.md` 补充写入中显示失效场景；`技术文档.md` 键盘输入流程补充 `E_VDD_RECOVERY_REQUIRED`。

## 0.6.0 — 2026-12-09（生命周期收敛与宿主退出快速清理）

### Changed

- 新建专用调试实例默认 `ownership=ephemeral`、`close_policy=on_vsp_exit`：显式 release、客户端断开、daemon 退出都会安全关闭；`attached/managed/detached/attach_only` 仍只归位，不关闭。
- Job Object 只绑定 `ephemeral + session` 且 `close_policy` 允许关闭的新启动进程；接管/复用用户窗口不加入。
- `close_on_release` 保留兼容：`true → on_release`，`false → never`；显式 `close_policy` 优先。
- 普通客户端断开仍按 `VSP_DAEMON_IDLE_MS`（默认 300s）保留虚拟屏；MCP 宿主退出通过 proxy `host-exit` 上报，按 `VSP_HOST_EXIT_GRACE_MS`（默认 5s）快速清理。
- `scripts/verify-package.ps1` 默认路径改为按 csproj 版本推导；`VScreenPilot.iss` 不再内置版本化 `SourceDir` 默认值，必须由 `scripts/build-installer.ps1` 传入。

### Added

- `close_policy=on_vsp_exit`：release/断开/daemon 退出都关闭。
- `VSP_HOST_EXIT_GRACE_MS`（默认 5000，0–60000）。
- 内部 control op `host-exit`，由 proxy 在 stdin EOF 时调用。
- 错误码 `E_SECURITY_BLOCKED`（密码控件禁止读取/复制）。

### Removed

- 停止 winget 发布渠道：删除 `packaging/winget/` 清单、`scripts/update-winget.ps1` 与 release workflow 的 winget 回填/提交步骤；`check-version.mjs` 不再校验 winget。此后只发布 GitHub Releases。
- 关闭 winget-pkgs 未合并的 VScreenPilot 0.4.0 PR，并删除个人 fork；winget 上不存在已发布的 VScreenPilot 包。

### Docs

- 技术文档、README、README.en、需求文件、errors、docs/README、发布手册同步 0.6.0 生命周期与 physical 模式；工具参数与错误码分别以技术文档 §6、errors 为准。
- 5 份 2026-12 实测/复核/修复方案/验证记录提炼为 `docs/故障模式与对策.md` 后删除；历史原文可查 git。
- 文档收敛：除 CHANGELOG 外只描述当前状态与原因；技术文档 §17 收缩为关键取舍、兼容保留项与故障模式指针，§4.11 改为共享约束，§6 恢复“一节一工具”编号；需求文件重构为产品需求与行为契约（目标、不变量、能力模型与验收），逐工具参数统一指向技术文档 §6；errors 摘要表补齐 6 个缺失错误码。
- 发布手册补全发版前置、端到端流程总览、契约基线入库、工具变更同步清单、tag 前置检查、失败恢复与版本引用手同步；`ci.yml` 增加版本一致性检查。
- 基线目录下的 `cli.json`、`errors.json`、`manifest.json` 加入 `.gitignore`，只入库 `server.json`。
- README.en 列表断裂、README 的 npm `EBADPLATFORM` FAQ、`keep_foreground` 提前释放说明、`save_path` roots 说明修正。

## 0.5.0 — 2026-12-06（CCW 安装实测 + 感知/窗口/批处理）

### CCW 安装实测修复

#### Added

- 新增 `ensure_display`：显式挂载/修复显示；`get_environment` 改为只读，不再隐式挂屏或做 IOCTL。
- 新增 `VSP_DISPLAY_MODE=virtual|physical|auto`：`physical` 直接操作主屏工作区（`isolation=none`），`auto` 需 `VSP_ALLOW_PHYSICAL_FALLBACK=1`。
- 新增 `--recover-display`：管理员权限下全局串行重启 `ROOT\DISPLAY\0000`，带 10 秒冷却。
- 新增 `--elevated-broker` + `VSP_BROKER_PIPE`：Medium daemon 通过窄口 High broker 驱动提权安装器。
- 新增错误码：`E_DISPLAY_LOST`、`E_VDD_DEVICE`、`E_VDD_IO`、`E_VDD_NOT_MOUNTED`、`E_VDD_OPEN`、`E_VDD_RECOVERY_REQUIRED`、`E_DAEMON_STOP_TIMEOUT`、`E_NO_WINDOW`；错误包新增 `auto_retry`。
- `capture_screen` 新增 `wait_for_display_ms`（默认 0）：已有显示丢失时快速返回 `E_DISPLAY_LOST`；正数最多等待自愈。
- Debug 构建新增 `VSP_TEST_MODE=1` + `vsp-test-display-lost.flag` 可控丢屏注入，用于验证 `capture_screen` 快速失败；Release 构建不编译该钩子。
- `read_property_grid` 新增 `reveal=auto|never`：auto 逐行选中读取值，never 完全不注入输入；`read_table(mode=label_value)` 固定 never。
- `read_property_grid` 新增 UIA `ScrollPattern` 自动滚动：请求页超出已实现行时从顶部逐页累计（500 行 `reveal=never` 通过），返回 `row_select_autoscroll_pages`；达到上限返回 `row_select_autoscroll_incomplete`。`reveal=auto` 会滚动到 `row_start` 并逐视口 reveal，按行名合并值（跨视口 40 行 40/40；120 行 102/120，遮挡行返回 `row_select_reveal_partial`）；非滚动网格仍返回 `row_select_reveal_limited`。
- `read_property_grid(reveal=never)` 枚举标签时跳过逐元素值读取，500 行读取从约 90s 降到约 22s。
- 新增 `IVddIo` 测试缝：可注入卡死/超时 IOCTL，单测验证调用有界、`IsFaulted`/`LastIoError` 正确，故障后心跳不再发起 IOCTL。
- `launch_or_place_app(place=true)` 放置失败时自动尝试一次 `ensure_on_display`（同完整性目标），成功返回 `placement_fallback=ensure_on_display` 警告。

#### Changed

- `VddIo` 所有 IOCTL 有界：超时后不再执行无界 `GetOverlappedResult(..., true)`，改为后台收尾；`VddDevice.Dispose` 不再等待 `_ioGate`。
- `CmProbFailedPostStart` 修正为 43，新增 `CmProbFailedStart=10`；`E_DRIVER` 拆分为可行动的显示/驱动错误。
- 显示分辨率请求失败时回退当前/最接近模式，返回 `display_degraded`、`requested_mode`、`actual_mode`、`supported_modes`。
- `virtual_screen` 改为当前虚拟屏；新增 `desktop_bounds` 与 `work_area`。
- `shutdown` 增加 5 秒硬退出 watchdog；registry 增加 `stopping`、stale 清理和真实 owner 来源。
- `--cli stop` 等待进程退出，超时返回 `E_DAEMON_STOP_TIMEOUT`；`--force` Kill 后 `WaitForExit`。
- `list_windows.title_contains` 先匹配真实标题再脱敏；新增 `include_titles` 与 `title_match`。
- `launch_or_place_app` 支持子进程窗口接管、`on_no_window=fail`、`candidate_windows`，并校验放置结果（`placed/placement_error`）。
- attach/get_ui_tree/snapshot 增加 UIPI 预检；`snapshot{include_screenshot:true}` 对 High 目标仍返回截图，但 tree 标记 `blocked_reason=uipi`。
- `--doctor` 增加 `display` 段、`pnp_problem_code`、`display_ready`、`overall_ready`、`supported_modes`。
- `click_ref` 的 `hit_match` 改为以点击前命中元素为准；无效 bounds 返回未知而不是 false；宽扁属性行未显式 `at` 时优先点 `label`，每次尝试前刷新 bounds。
- `read_property_grid` 改为“先定位当前页、只 reveal 当前页”，修复 `row_start>120` 永远读不到值的问题；语义值来源标注更准确（`row-select`/`uia-value`）。
- `read_property_grid` 标记为非只读工具（`readOnly=false`、`mutates=true`）；只读会话自动补 `reveal=never`，嵌套 `run_actions` 需显式传 `reveal=never`。
- `ElementValueReader` 在 MSAA/Win32 按点读取前检查点是否仍在目标窗口；被遮挡时返回 `point_occluded`，避免读到遮挡窗口文本。

#### Fixed

- `--recover-display` 改为异步读取 `pnputil` 输出，避免输出管道填满导致 `WaitForExit` 超时失效。
- broker 默认只接受与自身同路径的 `VScreenPilot.exe`；`dotnet` 宿主需 `VSP_BROKER_ALLOW_DOTNET=1`。
- elevated broker 管道使用 Medium mandatory label 创建；Medium 主 daemon 可以连接 High broker，不再因完整性标签报 `Access to the path is denied`。真实 `Setup.exe → CommonInstall.exe` 安装器已通过 Medium→High broker 启动、读树和点击。
- 已知限制：Windows 11 打包版 Notepad 的 `launch_or_place_app(place=true)` 在 175% 主屏 + VDD 下仍可能返回 `E_TARGET_OFFSCREEN`；强制还原最小化窗口再放置曾观察到 VDD 43，建议使用 `place=false` + `ensure_on_display`。
- 正常 EOF/空闲退出也启动 6 秒 exit watchdog；窗口归位与 UIA/COM 释放移入 3 秒清理预算。
- `snapshot` 在 UIPI 下 root 为空时合成 root-only 树，仍返回截图并标记 `blocked_reason=uipi`。
- 非最大化放置不再要求窗口左上角精确等于工作区原点，避免误报 `E_TARGET_OFFSCREEN`。
- VDD 故障后心跳停止发起 IOCTL，避免后台收尾线程累积。
- physical/故障状态不再重复枚举显示模式。
- 新增 `--display-mode` CLI 参数；`VirtualDisplayController` 实现 `IWorkAreaProvider`。
- `E_DISPLAY_LOST`、`E_VDD_NOT_MOUNTED`、`E_VDD_RECOVERY_REQUIRED` 进入实际错误路径。
- `--doctor` 通过 `wevtapi` 查询 WUDF 10111；`get_environment` 叠加 broker 的 apps/foreground。
- watchdog 退出保留 dead registry 的 `last_exit`；诊断视图使用真实 `Elevated` 和 display mode/state/ready。
- physical 模式下 `channel=input` 点击不再因 `_cursorGuard` 为空抛 `NullReferenceException`；光标护栏回调改为空安全。
- `read_property_grid` 对 WinForms PropertyGrid 逐行选中以读取值编辑框，返回 `source=row-select`；空值/分类行明确 `value_empty`，不再需要外部脚本逐行 `Ctrl+C`。
- `read_property_grid` 工具超时与 `run_actions` 单步默认超时提升到 60s，避免 25–39 行属性网格在批次中误报 `E_TIMEOUT`；工具自身超时提升到 120s，覆盖 500 行读取。
- `read_property_grid` 逐行选中前检查 UIPI、交互桌面、前台获取与点遮挡；失败返回 `row_select_skipped_uipi`/`row_select_foreground_failed`/`row_select_occluded`，不再盲点其他窗口。
- `read_property_grid` 注入期间暂停光标/焦点护栏；`freshness=stable` 与 `row-select` 同时使用时不再丢值（返回 `stable=false` + `stable_skipped_after_row_select`）。
- `read_property_grid` 自动排除 ListView 列头（`Header/HeaderItem`、`SysHeader32`、列头区域文本）与滚动条内部 Button/Thumb，避免把“第一列”当成属性行。
- `read_property_grid` 在行选中前判断点击点是否落在窗口/网格可见区；不可见时先 `ScrollItem.ScrollIntoView`，修复 40 行以上跨视口读取时的 `row_select_out_of_window`。
- `read_property_grid` 在 provider 只实现可视行时自动滚动；仍无法前进时返回 `row_select_autoscroll_incomplete`/`row_select_out_of_window` 告警。

### 感知/窗口/批处理改造

#### Added

- 新增 `read_element`：一次返回 value/text/help_text/item_status、toggle/selected/expanded、enabled/visible/offscreen、focus、patterns、source/confidence、bounds，并支持 `freshness=live|stable`。
- 新增统一值读取链：UIA Text/Value/Legacy/属性 → MSAA `accValue`/`accDescription` → Win32 `WM_GETTEXT` → 剪贴板/OCR（显式允许时）；失败返回 `E_VALUE_UNREADABLE` + `tried[]`。
- 新增 `read_property_grid` 与 `read_table(mode=label_value)`：覆盖整行单元素、行内标签/值单元格、只有 MSAA/剪贴板三种属性网格形态；支持 `freshness=stable` 行级指纹。
- 新增 `read_clipboard`/`write_clipboard`/`copy_text`/`wait_for_clipboard_change`；`copy_text` 支持 `copy_mode=row|cell|raw`，属性网格默认复制整行并解析 `name\tvalue`，默认还原剪贴板。
- 新增 `ensure_on_display`/`refresh_element`/`select_element`/`expand_element`；只读会话可执行 `select_element`/`expand_element`/`copy_text` 与只读 `run_actions` 批次。
- `run_actions` 支持 `as`/`collect`/`for_each`、`total_timeout_ms`（覆盖外层 120s）与 `max_output_bytes`；白名单加入所有新读工具。
- `press_keys` 的 `keys` 支持字符串数组（数组=一个组合键，如 `["Ctrl","End"]`），`sequence` 表示多个组合；新增 `hold_ms`/`repeat`/`delay_ms`。
- `wait_for(type=ready)`：窗口可见 + WM_NULL 响应 + bounds 稳定 + 可选元素存在。
- `snapshot` 支持 `semantic_only`（不挂载虚拟屏）与 `root_strategy`；`get_ui_tree` 支持 `time_budget_ms`/`cursor`/`root_strategy`/`next_cursor`；`find_element`/`snapshot`/`get_ui_tree` 共用 root 选择器。
- `launch_or_place_app(position_guard=true)`/`ensure_on_display(guard=true)` 可启用持续 `position_guard`：daemon 每 500ms 轮询，窗口被应用搬出虚拟屏时自动移回（含主窗口与对话框）。
- `launch_or_place_app` 的 `close_on_release` 默认改为 `false`：release/daemon 停止保留应用并归位，不再默认关闭；只有显式 `close_on_release=true` 才关闭。`managed` 应用也不再加入 kill-on-close Job。
- `get_ui_tree` 的 `cursor` 改为 DFS offset 分页：`next_cursor` 是已返回节点数，继续调用可逐页读完；页面带 `depth/has_children`。
- `find_element(new_snapshot=true)` 现在用实时属性覆盖缓存；`read_element(backend=uia|msaa|win32)` 可显式选择值读取后端。
- 剪贴板原语带 sequence；`copy_text` 返回 `raw`/`parsed`/`changed`。
- `read_screen_text` 新增 `mode=locate|verbatim`；没有高精度引擎时 `verbatim` 明确返回 `E_OCR_ENGINE_MISSING`。
- 新错误码：`E_VALUE_UNREADABLE`、`E_OCR_ENGINE_MISSING`、`E_APP_OWNER_LOST`、`E_DAEMON_DOWN`、`E_DAEMON_STARTING`。
- 默认架构改为“前端 MCP + daemon ToolRpc”：前端持有 stdio/tools-list/schema 与 MCP 生命周期，daemon 只执行工具；daemon 崩溃后自动重启，`tools/list` 不消失，停止/断开返回 `E_DAEMON_DOWN`。
- 新增 `--legacy-mcp` 保留旧的 daemon 内 MCP 模式；`--cli stop` 写入 stop marker，前端不再自动拉起。
- 接入 PaddleOCRSharp 6.2.0（含 Paddle.Runtime.win_x64 原生库与模型）作为 `read_screen_text(mode=verbatim)` 的高精度引擎；返回行级 `confidence`。许可证与分发声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)（Apache-2.0）。
- 工具数增至 41；`ToolSchemaSnapshotTests`/`ReleaseReadinessTests`/审计基线同步更新。
- `click_ref` 新增 `at=center|label|value`、`select_only`、`max_attempts`，返回 `attempts[]`/`hit_match`/`hit_source`；点击后按 runtime_id/name+control_type+bounds 校验命中，不一致时按剩余位置重试，`select_only` 不降级坐标点击。
- `click` 返回 `bounds_source` 与 `dpi_scale`；坐标点击没有目标 ref，`hit_match` 恒为 null。
- `find_element` 新增 `backend/freshness/refresh/quiet_ms/include_values`：`live` 使用实时属性，`stable` 在 `quiet_ms` 内二次采样，`include_values` 返回 `value/source/readable`；输出增加 `stable/warnings/snapshot_generation`。
- `ensure_on_display` 新增 `mode=move|restore|none` 与 `guard_ttl_ms`，目标必须是已接管窗口，否则 `E_APP_OWNED`；guard 按窗口设置。
- `launch_or_place_app` 新增 `ownership=attached|managed|ephemeral|detached`；`ephemeral` 默认 `close_policy=on_disconnect`，`detached` 不加入 Job。
- `release_environment` 新增 `close_policy` 覆盖；`on_release/on_disconnect/on_daemon_exit` 只在对应触发来源关闭，`detached` 始终只归位。
- `get_environment.apps[]` 返回真实 `ownership/close_policy/owner_alive/windows[]`，`windows[].position_guard` 按窗口返回。
- daemon 启动等待改为 200→400→800→1600→2000ms 指数退避；`InstanceRegistry` 记录 `crash_count/last_error`，`--cli status` 的 `uptime_ms` 改为 daemon 启动时长。
- `close_policy` 现在真正按触发来源生效：`on_dirty=abort` 时走安全关闭（发 WM_CLOSE、不强杀），未关闭则归位，避免窗口留在已摘除的虚拟屏。
- 崩溃状态保存真实 `ownership/close_policy/owner_last_seen`；恢复时保留这些字段，并在原显示器不存在时 clamp 到主屏。
- `click_ref` 的 `hit_match` 在 runtime_id 不同时继续按 name/control_type/bounds 判定，修复属性网格标签/值单元格和 MSAA ref 的误判。
- `wait_for(element_stable/element_value)` 支持 `ref`，`ui_idle` 支持 `hwnd`；value 读取统一走 `ElementValueReader`。
- `get_ui_tree` 的 `max_depth` 只在确实还有更深子节点时截断；分页到达内部上限时明确 `cursor_limit`。
- `find_element(within)` 的 `freshness` 使用非缓存读取；`include_values` 支持 MSAA；`backend=msaa` 与 `within` 组合明确返回 `E_INVALID_ARG`。
- takeover 使用请求的 `ownership`；`ephemeral` 接管已有窗口也会在断开关闭。

#### Changed

- `get_element_text` 改用统一值读取链；密码控件不返回值，也不会走剪贴板/OCR。
- `find_element`/`read_table`/`get_ui_tree` 的语义读取不再强制窗口在虚拟屏上；截图/OCR/坐标/键盘/剪贴板仍要求 on-display。
- `ArgumentValidator` 对范围/枚举/类型分别生成可行动错误消息（如 “不能小于/大于”）。

#### Docs

- 文档收敛：`技术文档.md` 成为唯一 as-built 事实源；补齐 9 个新工具契约、`for_each`/`item_as`/`collect`、`label_value`、所有权状态机、统一值读取链与 RootSelector。
- 已完成的改造方案、进一步修复方案、`docs/架构说明.md`、`docs/架构规则.md`、`docs/2026-11-剩余任务与Issue复核.md` 与 `docs/audit/` 历史报告已提炼进 `技术文档.md` §14.4、§15.3、§15.8、§17 后删除。
- `docs/README.md` 重写为当前索引；README、CONTRIBUTING、需求文件、发布手册中的工具数与链接同步为 41。
- 已删除文档的原文可在 git 历史中查看；本文件历史段中的 `docs/audit/*` 路径只表示当时的归档位置，不再指向现存文件。

#### Known limitations

- 同 daemon 连续 VDD 挂载/卸载在本机测试中第 7 次前可能触发 WUDF `error=1291` → 设备 43；产品侧保证快速失败（`E_VDD_DEVICE`）与 `--recover-display` 恢复，不保证第 7 次仍成功。
- CCW 12 行 Custom 属性网格未取得含 PanelView 800 设备的有效工程样本；覆盖以真实 CCW 30 行网格与 500 行确定性靶标为准。
- `reveal=auto` 跨视口读取时，被遮挡行可能返回 `row_select_reveal_partial`；大网格建议按 `row_start` 分页或用 `reveal=never` 读标签。

## 0.4.0 — 2026-11-27（issues I-01 ~ I-14 修复批次）

### Added

- `click`/`click_ref`/`click_text` 注入前做只读命中测试，返回 `hit_element`/`hit_source`；新增破坏性目标护栏（`E_DESTRUCTIVE_TARGET`）与 `allow_destructive`。
- 新增 `select_tab`/`close_tab`：按名称选中/关闭标签页，避免坐标误点右缘 `✕`。
- `find_element` 新增 `new_snapshot`/`scope`，返回 `snapshot_age_ms`/`snapshot_root_hwnd`/`outside_snapshot`/`sources[]` 与元素 `hwnd`。
- `press_keys`/`type_text` 新增 `target=app/current_dialog/foreground`；`E_BLOCKED` 的 `dialogs[]` 增加 `suggested_target`。
- `click` 新增 `settle_ms`/`abort_on_window_change`，多击逐击检测新顶层窗口并返回 `clicks_done`/`aborted`/`opened_dialog`。
- `click` 返回 `focus_before`/`focus_after`/`focus_changed`/`delivery`/`suspect_noop`，用于区分“没点中”和“命中但无视觉变化”。
- 新增 `read_table`：GridPattern/TablePattern 优先，DataItem 树回退；支持列过滤、`row_start`、`within`、`include_header` 和单元格上限。
- 新增 `lease_input`：会话级前台租约（acquire/release/renew/status），`keep_foreground` 等价于 30s 租约；`exclusive=true` 启用 200ms 前台守护，`force=true` 会移除对方租约。
- `run_actions` 白名单动作序列，一次调用完成点击→改值→确认，整批共享一个租约；已有租约时续期而不是误释放；`steps[].timeout_ms` 支持协作式单步超时。
- `launch_or_place_app` 新增 `lifecycle=session/detached`、`fit=clamp/keep`；detached 应用不加入 Job，daemon 崩溃/退出后继续运行；`fit=clamp` 使用 DWM 可见边界并返回 `fit_adjusted`/`requested_bounds`/`applied_bounds`。
- `state.json` v2：保存 detached/dedicated/owner/clientKey/tempProfile，崩溃后把存活窗口重新登记为待认领应用；客户端连接时按 `clientKey` 自动认领匹配窗口；`get_environment.apps[]` 返回 `detached`/`recovered`，`session` 返回 `previous_pid`/`previous_started_at`/`state_age_ms`/`input_lease`。
- `capture_screen`/`snapshot` 的 `scale` 上限提高到 4（超采样）；`read_screen_text`/`click_text` 新增 `upscale`（0=auto）。
- 读类工具（`capture_screen`/`read_screen_text`/`click_text`）默认把越界区域裁剪到虚拟屏并返回 `clipped`/`requested_region`；新增 `on_out_of_bounds=error` 恢复旧报错；断言类保持报错。
- `read_screen_text` 返回 `ocr_source_width/height` 和 `ocr_scaled_width/height`。
- `close_tab` 在 Ctrl+W 回退前先选中目标标签页，避免关闭当前活动标签页。
- `set_display` 新增 `fit_windows`（或 `VSP_FIT_MANAGED_WINDOWS=1`）：重排时把仍大于新虚拟屏的受管窗口缩到屏内。
- `click_ref` 输出补 `suspect_noop`。
- `CursorGuard` 在输入租约活跃时保持暂停，租约释放后恢复。
- `assert_region`/`wait_for` 新增 `clip`：断言/等待区域越界时可显式裁剪（默认仍报错）。
- `read_table` 树回退按全局列锚点对齐，缺格不再导致后续列左移。
- OCR 放大默认改为 bilinear，`VSP_OCR_UPSCALE=nearest` 可切最近邻。
- PNG 超采样默认 bilinear，`VSP_PNG_UPSCALE=nearest` 可切最近邻。
- `click` 多击命中新顶层窗口默认中止；`E_DESTRUCTIVE_TARGET`、`E_ELEMENT_AMBIGUOUS`、`E_INPUT_LEASE_CONFLICT` 新错误码。
- `find_element` 在 `scope=app` 下先按快照根分组，再应用 `prefer`，避免旧窗口元素抢占 `index=0`。
- `type_text`/`set_element_value` 新增 `strict_verify`：回读不一致返回 `E_VERIFY_FAILED`（默认 `false`）。
- `type_text`/`press_keys` 新增 `hwnd`：可指定受管对话框作为输入目标。
- `launch_or_place_app` 新增 `place`/`maximize`：可只移动不最大化，或保留当前 bounds。
- `find_element` 新增 `within`：按容器 ref 做 UIA 子树查找。
- `invoke_element` 新增 `select_text`：展开 + 子树精确匹配 + 唯一选中，多命中返回候选。
- 解析 `element_ref` 时对离屏控件尝试 `ScrollItemPattern.ScrollIntoView`。
- TraceLog 每条 `tool_call` 增加 `summary`（ref/verified/observed.changed/snapshot_id/frame_id 等）。
- `--read-only` / `VSP_READ_ONLY=1`：只读会话，写工具返回 `E_READ_ONLY`；共享 daemon 按客户端握手生效。
- 新错误码：`E_BLOCKED`、`E_VERIFY_FAILED`、`E_NEEDS_HUMAN`、`E_ELEVATION_REQUIRED`、`E_READ_ONLY`。
- 新增 `list_windows`：列出顶层窗口（hwnd/pid/进程/类/bounds/是否在虚拟屏/是否受管/是否提权），非受管窗口标题脱敏。
- 新增 `get_processes`：按名称/pid 查进程、启动时间、是否提权、窗口数；用于安装/构建等长任务。
- 新增 `set_display`：运行期切换虚拟屏几何（800–3840 × 600–2160），不必重启 daemon。
- `wait_for` 支持 `type=process`（`running`/`exited`），可直接等安装器/构建退出。
- `launch_or_place_app` 支持 `hwnd` 精确接管对话框/弹窗，只接受顶层窗口；新增 `on_no_window=leave|kill`。
- `click` 新增 `context_menu`（补发 `WM_CONTEXTMENU`，仅允许 `button=right`）与 `interval_ms`（自绘控件多击间隔）。
- `type_text` 新增 `pace_ms`，并修复 `chunk_chars`/`verify_every` 未传入实际写入请求的问题；小 chunk 自动提高回读间隔。
- `get_processes` 默认不枚举窗口（`include_windows=false`），一次 EnumWindows 建 pid→窗口表；`elevated` 按 pid 缓存。
- `list_windows`/`get_processes` 返回 `total`（截断前数量）；`list_windows` 只认本会话虚拟屏设备。
- `wait_for(type=process)` 不再挂载虚拟屏；`launch_or_place_app` 只有拿到窗口才挂载虚拟屏，纯控制台启动不会挂屏。

### Changed

- 工具数 25 → 30；schema 基线切到 `tools/audit/baseline/0.4.0`；版本号 `0.4.0`。
- `click(clicks>1)` 默认中止后续点击（`abort_on_window_change=true`）。
- `launch_or_place_app` 默认 `fit=clamp`：超出虚拟屏的窗口会被缩到屏幕内。
- **进度通知默认关闭**：只有 `VSP_PROGRESS=1` 才发送 `notifications/progress`，避免客户端无法关联 token 时反复断链。
- **daemon 空闲退出默认从 5s 提高到 300s**：客户端短暂断链/重连不再关闭作业对象、连带杀掉已启动的应用；`VSP_DAEMON_IDLE_MS=0` 仍表示立即退出。
- **无窗口不再视为失败**：`launch_or_place_app` 对控制台/启动器/静默安装器返回 `launched=true, window=false, alive/exit_code`，且不再杀进程树、不再提前加入作业对象；`on_no_window=kill` 可显式终止。控制台程序 1.2 秒判定无窗口，不再等满 `wait_ms`。
- **`set_display` 改为独占写操作**：与 capture/snapshot 互斥；失败回滚、位置被忽略时置 `PositionFallback`，并默认重排跑出屏的受管窗口。
- 小窗口先等最多 3 秒找更大的主窗口，超时才接受当前小窗，避免把 splash 当成主窗口。
- 启动失败：Win32 740/5 映射为 `E_ELEVATION_REQUIRED`，2/3/193 映射为 `E_APP_START`，不再落到 `E_INTERNAL`。
- `get_environment`/`snapshot` 的前台信息在非受管窗口时也返回 hwnd/pid/进程名/是否提权（标题仍脱敏）。
- 小窗口（对话框/解压器）尺寸稳定且不可调整大小时提前接管，不再等满 `wait_ms`。
- `launch_or_place_app` 按 `hwnd` 接管对话框时，release 会还原该对话框的位置。
- `snapshot` 后默认保留最近 3 代 ref（`VSP_REF_GENERATIONS` 2–10），长流程不再“多看一眼就失效”。
- 目标窗口被模态对话框禁用时，输入/元素操作提前返回 `E_BLOCKED`，不再发送按键。
- 目标进程完整性级别高于服务端时，输入/点击/元素操作返回 `E_ELEVATION_REQUIRED`，不自动提权。

### Removed

- 移除 CI/发布中的 `arch_metrics --enforce` 与 `doc_metrics --check` 阻塞；`arch_metrics.py` 仅保留 `--inventory` / `--selftest` 作为本地参考。
- 移除 PR CI 的 `check-version.mjs`；版本一致性只在发布流程按 tag 校验。
- 移除 CI/发布的 `capture_baseline` + `compare_baseline` 阻塞步骤；`ToolSchemaSnapshotTests` 继续校验 30 工具 schema。
- 精简 `ArchitectureFitnessTests`：删除文件行数、测试数量、组件映射、record 基线存在性、allowlist 空等风格闸门，保留命名空间/IVT/引用方向/Automation public 类型等真实边界。
- 删除 `tools/audit/doc_metrics.py` 与 `docs/架构说明.md` 的自动度量块。

### Docs

- 技术文档重构：补 0.4.0 工具契约、屏幕/输入租约矩阵、错误码 63、验收矩阵与已知限制；T1–T3 重构史曾归档到 `docs/audit/2026-11-重构史.md`（后并入技术文档 §17，原文见 git 历史）。
- 新增 `scripts/check-doc-facts.ps1`，CI 校验工具数、错误码、环境变量与文档一致。

### Tests

- 新增 `ElementRefStoreTests`；schema 合同基线切到 `tools/audit/baseline/0.4.0`（历史 `3ddb85b`/`0.3.1-dev` 保留）。
- 新增 `WaitServiceTests`、`FocusGuardTests`、`JsonArgReaderTests`、`ActionBatchContentTests`，并扩展表头、帧缓存、租约、窗口变化与崩溃恢复测试；质量修复批次新增租约延迟归还/TTL、FrameStore 单客户端字节配额、缺失 `startedAt` 恢复与批次步骤标记测试（单元 365）。
- 破坏性护栏的 off 策略测试改用策略重载，不再修改进程环境变量，消除并行测试的偶发失败。

### Fixed

- `run_actions` 内的 `wait_for` 不再二次获取会话读锁（`NoRecursion` 下会抛 `LockRecursionException`）；外层已持读锁时直接复用。
- `type_text` 的 `pace_ms` 现在同时作用于验证与非验证键盘路径。
- `wait_for(type=pixel_diff)` 读取文档字段 `min_changed_ratio`（兼容旧 `threshold`），并校验 0..1；schema 补齐 `tolerance`。
- `read_table` 表头为空、重复或少于实际列数时补齐为 `colN` 并对重名去重，避免列值被跳过或覆盖。
- `FrameStore` 的 `Latest`/`Snapshot` 按客户端过滤；单客户端配额改为 6 帧 / 16MB，全局淘汰优先选仍有多帧的最忙客户端，并保留每个客户端最新 1 帧，避免跨客户端基线串用。
- `FocusGuard`/`CursorGuard` 的租约判断改为全局租约；普通输入结束不再清除其他客户端仍在有效期内的前台租约；较短的新租约也不再缩短更长租约的暂停时间。
- `ForegroundLease(force=true)` 抢占时保留对方的 `PreviousForeground`，对方稍后 release/drop 时归还；仍有其他活跃租约时只延迟归还，不抢回前台；待归还目标增加 120s TTL。
- `lease_input release` / 客户端断连 / `release_environment forceAllClients` 恢复前台前检查剩余租约，并在全量清理时归还最早捕获的前台；非独占 release/renew 不再停掉其他客户端的独占守护。
- `run_actions` 转发嵌套 `snapshot`/`capture_screen` 的 image/resource_link 内容块，并插入 `[step N] action` 文本标记；有失败步骤时设置 `isError=true`。
- `invoke_element` 接入破坏性目标护栏，并新增 `allow_destructive`；`select_text` 只选择不触发，不套用该护栏。
- `wait_for` schema 补齐 `window.state/min_width/min_height`、`text.pid`、`pixel_diff.tolerance/threshold`。
- `RequiredInt`/`RequiredCoordinate` 先校验 JSON 类型，非法输入返回 `E_INVALID_ARG` 而非 `InvalidOperationException`。
- 崩溃恢复不再仅凭 PID 相同跳过；按 PID + 启动时间判断，避免 PID 复用漏恢复；旧 state 缺 `startedAt` 时按旧进程已退出处理。
- 多击窗口变化检测排除 tooltip/IME 候选窗口。
- `clientKey` 规范化路径大小写和末尾分隔符；自动认领同时兼容旧算法的原始/排序键，减少 0.4.0 开发状态重连后的重新接管。
- `get_element_text` 多读 1 字符，修复“刚好等于 max_chars”被误报截断。
- `release_environment` 在关闭动作后重新判断窗口存活，允许回收残留进程。
- `wait_for` 像素差分输出同时保留 `threshold` 并新增 `min_changed_ratio`。

### 已知限制与待验证

- I-07 不修应用复制行为；状态表改用 `read_table`/`ValuePattern`，不再依赖剪贴板。
- 本轮只做编译、单测、契约测试（365 + 14 通过）；未做 CCW 实机手工验收。
- `FrameStore` 的严格字节隔离保证两个客户端；第三个及以上客户端同时刷帧时仍受全局 8 帧 / 32MB 限制（每个客户端最新帧优先保留）。
- `select_text` 不触发候选项，因此不检查破坏性目标；选中后执行需显式 `invoke_element`/`click_ref`。
- 残留边界见 `技术文档.md` §17；`docs/2026-11-剩余任务与Issue复核.md` 已删除，原文见 git 历史。

## 0.3.0 — 2026-11-23（多客户端安全与生命周期收尾）

### Fixed

- **会话锁写优先**：`release_environment` 之前先判读锁，导致独占分支永远执行不到，release 可与 `snapshot`/`capture_screen` 并发。现在写锁优先；读工具最多等 10s，超时返回可重试的 `E_BUSY`，不再无限阻塞。
- **`wait_for` 不再被 release 卡死**：每轮只尝试 250ms 短读锁；release 持写锁时本轮返回 `last.reason=session_busy` 继续轮询，超时/取消逻辑不变。
- **`get_environment.session.screen_lease` 恒为 null**：组合根在构造后才注入 `ScreenLeaseProvider`，此前按值捕获导致字段永远缺失。改为延迟读取。
- **`snapshot.text` 格式**：`{disabled}`/`{focused}` 等状态标记与节点 header 同行，不再单独占一行。
- **`press_keys` 单大写字母**：`A` 现在带 Shift 输出大写，与文档一致。
- **MSAA 键盘回退**：按 `msaaHwnd` 反查 pid 再调用 `TypeText`，并在点击前校验点位，避免落到错误进程。
- **UIA 超时不再补点击**：UIA 坐标动作超时直接返回 `E_TIMEOUT`；退休代际中尚未执行的 UIA 动作会被丢弃，不会在重建后误点。
- **`--doctor`**：`LogRing` 有丢弃时输出 `log_dropped`；`TraceLog` 每 16 条 flush，错误记录即时落盘；遥测改为从 `StructuredContent` 读取 `code/stage`。

### Changed

- **断连清理语义**：客户端断开仍按 `abort` 保留窗口（不丢未保存内容），但超过 10 分钟无同 id 客户端接管时，维护服务按 `force` 回收；daemon 退出仍全量 `force`。
- **`on_dirty=save` 不强杀**：保存框未处理成功时返回 `kept` 并保留窗口；只有 `force`/`discard` 会结束临时 profile 进程。
- **`release_environment` 内部预算**：清理超过 60s 后，剩余应用标记 `kept` 并写 `warnings`，避免外层 90s 工具超时先到、handler 仍持写锁和屏幕租约。
- **强杀结果如实上报**：`forced_pids` 只记录真正发出的 kill；`AppReleaser` 按结果返回 `forced`/`kept`/`closed`；临时 profile 进程仍在运行时绝不删目录。`HasOtherWindows` 不再忽略无标题窗口，避免误杀带隐藏对话框的共享进程。
- **`find_element`**：`contains`/`regex` 扫描增加 8s 预算，耗尽时返回已收集结果并标记 `truncated`。
- **资源与限额**：`FrameStore` 单客户端保留 6 帧；`LogRing` 待写队列上限 4096 并暴露 `DroppedCount`；`ElementRefStore` TTL 扫描改为 30s 一次；`ScreenCapture` 实现 `IDisposable`，摘屏与退出时释放 DC 缓存；`VSP_*` 环境变量统一收敛到 `VspOptions`（默认值与优先级不变）。
- **架构阈值**：`max_type_lines` 由 400 调整为 420，`gt_400` 保留为提示性指标。

> 工具名、参数与 schema 未变，仍为 22 个工具。

## 0.2.2 — 2026-11-19（启动与输入通道修正）

### Fixed

- **单实例接管可能关闭用户原有窗口（安全）**：`launch_or_place_app(new_instance=true)` 在单实例应用（如 Win11 记事本）无法创建新窗口时会回退为接管现有窗口，但随后 `close_on_release`/`dedicated` 被无条件赋值覆盖。`release_environment` 因此会把用户原有窗口当成本会话启动的窗口关闭；`on_dirty=save/discard/force` 下还可能强杀共享进程，默认 `abort` 下也不会恢复窗口位置。现在回退时记录 `adoptedExisting`，保持 `close_on_release=false`、`started=false`，响应 `reused=true` 并写入 `warnings[]`。
- **记事本恢复标签不可见**：Win11 记事本无参数启动会恢复上次会话的标签。无参数启动且标题带文件名时返回警告，提示先 `snapshot` 确认标题，或传 `args` 指定文件。
- **Chromium/WebView2 输入文档错误**：`click` 描述声称 auto 会走 SendInput，实际默认不会；`gesture` 描述写 `channel=input`，但参数名是 `mode`。已修正工具描述和 server instructions。
- **fallback 参数不对称**：`click_ref`/`click_text` 新增 `fallback_input`；新增 `VSP_INPUT_AUTOFALLBACK=1` 进程级开关（默认关闭）。fallback 前补交互桌面检查，锁屏时返回 `E_NO_INTERACTIVE_DESKTOP` 而不是模糊的 `E_INPUT`。
- **match_visual 文档落后**：模板已支持 `scales`（0.5–2.0，默认 `[1]`），不再声称必须 1:1；README、技术文档同步。
- `--help` 补 `VSP_DISPLAY_WIDTH/HEIGHT/REFRESH/OFFSET` 与 `VSP_INPUT_AUTOFALLBACK`，并说明显示设置需重启 daemon。
- 新增 `InputPolicyTests`、`LaunchPolicyTests`；单测 120/120。

## 0.2.1 — 2026-11-19（修虚拟屏 ADD 回归）

### Fixed

- **0.2.0 回归：挂虚拟屏报 `E_DISPLAY_ADD`（新建的虚拟显示器未出现在拓扑中）**。0.2.0 为多 profile 改成“只认本次新出现的 device”，但 `DisplayTopology.List()` 会保留未激活的 Parsec 适配器（本机 `DISPLAY5`~`DISPLAY20` 共 16 个）；驱动 ADD 复用 `DISPLAY5` 时名字不变，判定永远不成立，3 秒后超时。
  - 判定改为“由不可用变为可用”：`Attached || Width > 0`，并排除其他 live profile 已认领的屏（`InstanceRegistry`）。
  - 新增纯函数 `DisplayTopology.PickNewLiveParsec` 与单测，覆盖“同名 detached 适配器复用时必须选中”；`VddProbe` 不受影响。
- `E_DISPLAY_ADD` 失败时返回 `details.before_live/after_live/display_index` 并写入日志，便于现场定位。
- **多虚拟屏时摘屏失败**：`VddDevice.RemoveDisplay` 把 index 按小端 UINT32 写在 offset 0，而驱动按 16 位大端读取；`index=0` 恰好正确，`index=1` 被读成 256 返回 `ERROR_INVALID_PARAMETER`，导致第二个 profile 的屏摘不掉并残留。改为按上游 `parsec-vdd` 的 16 位大端编码，并补单测。
- 跨 profile 的 `Local\VScreenPilot_DisplayAlloc` 保护范围扩大到“ADD + 解析 device”，避免两个 profile 冷启动时抢同一块新屏。
- 错误提示明确说明 detached 适配器不算“已存在”。

## 0.2.0 — 2026-11-18（多客户端共享实例）

### Added

- **多客户端共享实例**：首个 MCP 进程优先 spawn 独立 `--daemon`（`CREATE_BREAKAWAY_FROM_JOB`，Job 不允许时回退普通启动，spawn 失败再回退进程内 daemon）；后续进程作为瘦代理通过命名管道接入，第二个工作目录不再因全局互斥体 exit 3。
- **daemon 生命周期**：`VSP_DAEMON_IDLE_MS`（默认 5000，`0` 立即退出）在最后一个客户端断开后退出；首次启动保留 10s 连接窗口。
- **屏幕租约**：`VSP_SCREEN_LEASE_IDLE_MS` / `VSP_SCREEN_LEASE_WAIT_MS`；TTL 抢占写 `screen_lease_stolen`；`keep_foreground` 延长 30s 并暂停 FocusGuard。
- **per-client 隔离**：refs/apps/epoch/帧/artifacts/日志归属按客户端隔离；断开时释放租约并清理自己的窗口。
- **CLI 管理视图**：`--cli env|snapshot|screen|status|stop`；`snapshot` 返回管理员 `apps[]`（保留旧顶层字段）；`stop` 有活跃客户端时需 `--force`；`env --ensure` 明确提示只读忽略。
- **资源与观测**：共享 TraceLog、`VSP_TOTAL_BUFFER_MB` 跨连接输入预算、daemon 级共享限流、`session.clients[]` / `client_list` / `get_log` 按客户端过滤。
- **路径基准**：`save_path`/`target_path`/相对 exe 按调用方 cwd 解析，`VSP_CLIENT_CWD` 可覆盖。
- **测试**：`share-smoke.mjs`（共享/CLI/空闲退出）、`daemon-smoke.mjs`（daemon 崩溃/首个 proxy 崩溃）、租约与消息预算单测。

### Fixed

- `release_environment` 成功后真正归还屏幕租约（`ForceRelease`，此前 holder 会残留到 TTL）；手动 `--daemon` 首次连接窗口恢复为 10s。
- daemon/进程内 daemon 退出顺序改为停管道 → 清理 session → 删 registry → 放互斥体；`InstanceRegistry.Delete` 校验 pid，避免删掉新实例登记。
- `AttachToSpawnedDaemon` 使用单一 15s deadline 并复用 proxy 日志；握手改缓冲读；`MessageLimiter` 批量预留预算；`PipeHost` accept 不再被握手阻塞。
- `StdioProxy` 在 daemon 主动断开/崩溃时退出 3 并输出明确错误，不再伪装成正常退出 0。
- `get_environment` 增加 `session.role/daemon_pid/client_id/client_cwd/client_roots/clients[]/other_clients/screen_lease`；`release_environment` 增加 `client_id/display_kept_reason/screen_lease_released`；`--cli status` 增加 `client_list`。
- `get_log` 按 `client_id` 过滤并支持 `include_other_clients`；proxy 日志改为 `client-<pid>.log`。
- `save_path`/`target_path` 的相对路径按调用方 cwd 解析；补相对路径单测。
- `Profile` 超长名称截断+哈希；握手拒绝缺失/相对 cwd；完整性查询失败按拒绝处理。
- 显示 ADD 串行化并只认本次新出现的 device；`RemoveDisplay`/Dispose 兜底校验 device；控制管道请求限长；`stop` 先响应再退出。
- `FocusGuard` 只认租约持有者 apps；`focused_element` 校验 PID 归属；`_uiaBlockedPids` 按客户端隔离。
- 日志文件按进程 pid 分离，proxy/daemon 不再混写；trace 文件名加随机后缀。
- 默认 profile 不再静默回退 `Local\` 互斥体。
- MCP 管道单条消息上限（`VSP_MAX_MESSAGE_MB`，默认 16），超限关闭连接。
- 命名管道客户端完整性校验；默认拒绝 elevated/普通双向不一致。
- `find_element`/`get_ui_tree` 无目标时先返回 `E_NO_TARGET`，不再为了报错而挂屏。
- `get_environment` 增加 `client_id`/`screen_lease`；`snapshot` 的 windows/foreground、`wait_for` 文本候选、`read_screen_text` tracked 范围按客户端过滤。
- 修复 `snapshot`/`release_environment` 并发时快照字典的读写竞争。
- 修复 per-client artifacts 导致保留策略失效；daemon 运行期间每小时补扫一次旧目录。
- 修复 `launch_or_place_app{new_instance:false}` 仍按 daemon cwd 解析相对路径。
- 修复 proxy 在已连接后遇到 IO 失败时回退成新 daemon、丢失已消费的 `initialize`。
- 修复日志清理按旧文件名解析导致新日志永不清理；`get_log(source=file)` 不再跨 profile 读取。
- 修复 `InstanceRegistry` 在 `dotnet` 运行/改名 exe 下把存活实例判成 stale。
- 应用白名单改为客户端与全局取交集，空客户端白名单不再绕过全局限制。
- `release_environment` 失败时不再丢弃屏幕租约；释放顺序改为先写锁后屏幕租约。

## 0.1.0 — 2026-11-18（首次公开发布）

### Added

- 发布渠道固定为两条：GitHub Releases（安装版 + 绿色版）与 winget；不再提供 npm/NuGet/MCP Registry。
- `release.yml`：tag 触发 build/test/zip/GitHub Release；`check-version.mjs` 与 `check-docs-links.mjs` 纳入 CI。
- `THIRD-PARTY-NOTICES.md` 与 `scripts/update-winget.ps1`。
- Windows 安装版：Inno Setup per-user 安装包（`VScreenPilot-Setup-0.1.0.exe`），可选加入用户 PATH，自带卸载；同时保留绿色 zip。
- winget 多文件清单（version/locale/installer），`winget validate` 通过。

### Fixed

- `click_text` 纳入写操作调度：之前不持写锁，可能与 `click`/`type_text` 并发点击。
- 未知工具改为结构化 `E_UNKNOWN_TOOL`（含 `code/hint/docs/request_id`），不再是 SDK 生成的裸文本。
- 错误 payload 的 `docs` 改为可直接打开的 GitHub URL；安装包用户不再看到不存在的相对路径。
- 截图产物默认保留 7 天（`VSP_ARTIFACT_RETENTION_DAYS`，0 关闭），启动时清理旧会话目录。
- 测试从 48 增至 71：工具目录精确校验、错误 docs、产物保留、参数校验边界、smoke 收紧到 22 工具。
- 文档对齐：OCR 状态、测试覆盖、工具数量、未知工具行为、归档索引说明。

## 2026-11-15 — 修复轮（PPT 轮后续）

### Fixed

- **内联图片**：`ImageContentBlock.Data` 的契约是 base64 编码后的 UTF-8 字节；改用 `FromBytes`，`capture_screen` / `snapshot{include_screenshot}` 不再产生非法 base64。
- **`wait_for{type:"text"}`**：实现 UIA 文本查找（Name + Document/Edit 的 TextPattern），不再返回 `E_INVALID_ARG`。
- **`document_ready`**：改为三态；PowerPoint/Excel 根据窗口标题判断，未建模应用返回 `null` + `document_ready_reason`；PPT 尝试 `Ctrl+N` 与“空白演示文稿”磁贴。
- **`release_environment`**：默认 `on_dirty=abort`；`force`/`discard` 需要显式 `allow_data_loss=true`（错误码 `E_DATA_LOSS_REQUIRED`）。`abort` 保留应用跟踪与窗口位置；进程退出走 `force` 并摘屏。
- **`click_text`**：支持 `region`、`require_unique`；返回 `matches`/`ambiguous`，不再静默忽略 region。
- **大图元数据**：`preview` / `screenshot_preview` 在 `Text()` 之前写入，恢复 text/structuredContent 一致性。
- **脱敏**：`snapshot` 的 tree/windows/foreground/annotations、`read_screen_text`、`get_environment.focused_element` 都会过滤邮箱。
- **OCR 语言**：ASCII 查询优先 en-US，中文查询优先 zh-Hans，双向回退。
- **剪贴板**：HTML/RTF 也视为不可还原格式，触发回退或 `E_CLIPBOARD_UNSAFE`。
- **超时**：`E_TIMEOUT` hint 改为显式 `force + allow_data_loss` 重置；客户端取消也会把写锁交给仍在运行的 handler。
- **`run_script`**：纳入会话读锁，避免脚本执行期间被 release 摘屏。
- **outputSchema**：`click` / `press_keys` / `gesture` / `release_environment` 与实际返回对齐。
- **画布/观察**：`interactive_only` 保留 Name/Value/Text 非空的 Text/Image/Custom；OCR 支持取消。
- **指标**：`MetricsRegistry`，随 `get_environment.metrics` 返回调用数、错误率、平均/最大耗时、节点数、OCR 次数。
- **多 profile 输入**：`VSP_FOCUS_LEASE=1` 时用命名互斥体串行化输入，冲突返回 `E_FOCUS_OWNED`。
- **坐标降级**：`click{fallback_input:true}` 在 UIA/消息失败后使用 SendInput。
- **PPT 建文档**：开始屏幕磁贴不在 UIA 树时按比例估算点击，并校验标题。
- **体积**：启用单文件压缩，167MB → 64.8MB；启动约 330ms。
- **发布准备**：新增 `scripts/release.ps1`（生成 zip/哈希，不自动上传）。
- **剪贴板**：检测图片/文件格式；`auto` 回退 SendInput，显式 `channel=clipboard` 返回 `E_CLIPBOARD_UNSAFE`；`Restore(null)` 改为清空。
- **空快照**：`nodes<=1` 时重试一次并返回 `empty_reason`。
- **死进程**：`apps[]` 清理死亡超过 3s 的条目。
- **对话框**：root 是弹窗时 `dialogs[]` 补 `is_root:true`。
- **隐私**：`snapshot.text` 与窗口标题做邮箱脱敏，返回 `privacy_redactions`。
- **`readOnlyHint`**：`get_environment` / `snapshot` / `capture_screen` 改为非只读。
- **动作验证**：`click` / `press_keys` / `gesture` 返回 `observed{changed,ratio,region}`。
- **超时取消**：超时后取消 handler，并把 CTS 所有权交给 handler，避免继续注入。
- **静态文本**：`interactive_only` 保留有名字的 Text/Image/Custom 节点。
- **非默认 profile**：位置无法生效时接受实际坐标并标记 `position_enforced=false`，不再直接失败。

### Added

- `snapshot{annotate:true}`：元素框 + 序号 + 网格。
- `read_screen_text` / `click_text`：Windows OCR 文本定位。
- 标准 `resource_link` 内容块（大图 artifact）。
- `--cli env|snapshot|screen`：同一 exe 的 CLI 伴生入口。
- 48 个单元测试（新增图片 base64、document_ready、脱敏、叠加绘制、错误目录、OCR 匹配）。
- `SECURITY.md`、`CONTRIBUTING.md`、`CHANGELOG.md`、`README.en.md`。

## 0.1.0 初始实现 — 2026-11-14

- 官方 MCP C# SDK 2.4.0、20 个工具、虚拟屏隔离、UIA/MSAA、统一错误目录、写调度、快照代际。
