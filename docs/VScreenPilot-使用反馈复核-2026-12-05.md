# VScreenPilot 使用反馈复核（2026-12-05）

> **复核对象**：[`VScreenPilot-使用反馈与Issue清单-2026-12-01.md`](VScreenPilot-使用反馈与Issue清单-2026-12-01.md) 的 VS-001～VS-018。
> **复核环境**：Windows 10.0.26300 x64；CCW 23.00.00（`D:\Tools\CCW-23.00.00\CCW\CCW.Shell.exe`）；VSP Debug/Release 构建。
> **复核方式**：真实 CCW + VSP MCP（physical 模式，避免在当前机器反复挂载不稳定的 Parsec VDD），并对照源码与契约。
> **结论**：18 条中 **16 条在源码/单测/确定性靶标层面可判修复**，**2 条部分修复**（VS-015、VS-012 的 locate 模式）；VS-001/VS-010 的真实 CCW 场景仍待补验。500 行滚动、100%～200% DPI 矩阵与 `IVddIo` 故障注入已在本机通过。原始“属性网格/剪贴板没有读取通道”的核心评价已经过时。

---

## 1. 复核结果总表

| 编号 | 2026-12-01 问题 | 2026-12-05 复核 | 关键证据 |
| --- | --- | --- | --- |
| VS-001 | PropertyGrid 值完全读不到 | **已修复（源码+靶标；真实 CCW 25～39 行待复跑）** | `read_property_grid` 返回 12 行；读到 `10`、`1`、`10`、`Screen_1`、`#F8F8F8`、`4`、`#B0B0A8`；空行/分类行为 `value_empty` |
| VS-002 | 没有剪贴板原语 | **已修复** | `write_clipboard`→`read_clipboard`→`wait_for_clipboard_change` 返回 `changed=true`、新文本、序列号 |
| VS-003 | 窗口被应用搬走后报 `E_TARGET_OFFSCREEN` | **已修复** | 记事本移到 `-1800,-1600` 后 `ensure_on_display` 归位到 `0,0`，`on_display=true`、`moved=true` |
| VS-004 | `get_ui_tree` 静默截断、无分页 | **已修复** | `max_nodes=50` → `next_cursor=50`；按游标续读 → `next_cursor=100`，`truncated_reason=max_nodes` |
| VS-005 | 快照不刷新，读到上一个对象 | **已修复** | `find_element(new_snapshot=true)` 返回 `snapshot_generation=2`、`snapshot_age_ms`；`refresh_element` 返回 `refreshed=true` 与当前 bounds |
| VS-006 | daemon 崩溃后调用挂起十几分钟 | **已修复** | 强杀 daemon 后 `get_environment` **787ms** 返回成功（前端自动恢复/快速失败），无挂起 |
| VS-007 | 客户端断开后 `E_APP_OWNED` 残留 | **已修复** | 客户端 A 断开后客户端 B 接管同一 CCW 窗口，`reused=true`，无 `E_APP_OWNED` |
| VS-008 | `wait_ms` 超上限被描述成类型错误 | **已修复** | 实际消息：`参数 wait_ms 不能大于 60000（收到 90000）` |
| VS-009 | 默认 root 返回无关小窗 | **已修复** | CCW 默认 `root_reason=auto_main`；模态对话框为 `auto_popup`，不再返回 471×147 小窗 |
| VS-010 | `click_ref` 对 Custom 行不可用 | **已修复（代码+靶标；不计入实机闭环）** | 命中判定改为点击前元素、无效 bounds 返回未知、宽行默认 label；`reveal-grid` 回归通过；CCW 实机 12 行待复跑 |
| VS-011 | 没有等待就绪原语 | **已修复** | `wait_for(condition.type=ready)` → `satisfied=true`，97ms 返回；还支持 `ui_idle`/`element_stable`/`element_value` |
| VS-012 | OCR 精度不足，不能逐字核对 | **部分修复** | `mode=locate` 仍会误读（`Screen1`、`#BOBOA8`）；`mode=verbatim` + PaddleOCR 正确读出 `Screen_1`、`#B0B0A8`，并返回 `accuracy=verbatim` |
| VS-013 | 没有一次读全控件状态 | **已修复** | `read_element` 对复选框返回 `toggle=true`、`enabled=true`、`visible=true`、`patterns=[Toggle, LegacyIAccessible]` |
| VS-014 | `run_actions` 不能夹带读取 | **已修复** | 3 步批次（`read_property_grid` + `read_clipboard` + `read_element`）`ok=true`、`completed=3`；`read_property_grid` 单步默认超时已提升到 60s |
| VS-015 | 坐标体系不一致，容易点偏 | **部分修复** | 观察到 UIA bounds、截图与点击命中存在约 30px 不一致：点 770 未命中，点 790 命中；尚未用同一时刻的截图+UIA 采样定位根因。工具已返回 `hit_match`/`bounds_source`，建议用 `at=label/value` 或 `click_ref` 语义路径 |
| VS-016 | `press_keys` 只接受字符串 | **已修复** | `keys=["Ctrl","End"]` 被接受，返回 `keys="Ctrl+End"`；另有 `sequence`/`hold_ms`/`repeat` |
| VS-017 | `close_on_release` 默认有风险 | **已修复** | `launch_or_place_app` 默认返回 `close_on_release=false` |
| VS-018 | 停止 daemon 后窗口留在虚拟屏 | **已修复（实机）** | stop 后遗留 Notepad 窗口实际矩形 `(25,25)`，已回到主屏可见 |

---

## 2. VS-001 的实机细节

CCW 的“属性”面板结构：`PropertyGrid` 是一个 `Table`，每个属性行是一个 `Custom` 元素，值单元格只有在行被选中时才创建就地 `Edit`。本次修复后，`read_property_grid` 会：

1. 先按 UIA 枚举行标签；
2. 对没有值的行，按行坐标单击（轻量 SendInput，不依赖外部脚本）；
3. 读取该行现出来的 `Edit` 值；
4. 用 `source=row-select` 标记这些值，并缓存复用同一个编辑框以减少重复搜索。

实际读取（Screen_1 画面属性）：

```json
{
  "source": "row-select",
  "row_count": 12,
  "warnings": ["values_revealed_by_row_select=6", "some_rows_unreadable"],
  "values": {
    "垂直网格间距": "10",
    "画面编号": "1",
    "水平网格间距": "10",
    "名称": "Screen_1",
    "背景色": "#F8F8F8",
    "焦点光标粗细": "4",
    "焦点光标颜色": "#B0B0A8"
  }
}
```

“画面”“通用”“外观”等分类行，以及“访问权限”“描述”等空值行，仍返回 `unreadable_reason=value_empty`；没有再出现 `E_PATTERN_UNSUPPORTED` 或“表格没有可读行”。本次 12 行读取约 13 秒；39 行场景约 40 秒——**这是 2026-12-05 旧实现的真实 CCW 数据**；2026-12-06 新实现见 §3.2/§3.7（确定性靶标 12 行约 2.3s，真实 CCW 尚未在新实现上复跑）。

---

## 3. 本次复核发现并修复的新问题

### 3.1 physical 模式 `channel=input` 点击空引用

- **现象**：physical 模式调用 `click {channel:"input"}` 或 `click_ref` 的输入回退时返回 `E_INTERNAL: NullReferenceException`。
- **根因**：`SessionComposition` 把光标护栏回调写成 `() => host._cursorGuard!.Pause()`；physical 模式会将 `_cursorGuard` 置空。
- **修复**：改为 `() => host._cursorGuard?.Pause()` / `?.Resume()`。
- **验证**：修复后在 CCW“添加设备”对话框用真实输入点击“选择(S)”成功，`observed.changed=true`，随后“添加到项目”可用。

### 3.2 `run_actions` 的 `read_property_grid` 默认 15s 超时太短

- **现象**：`run_actions` 单步默认 15000ms；旧实现 12 行属性网格约 13s，稍大网格直接 `E_TIMEOUT`。新实现改为“先定位当前页、只 reveal 当前页”，确定性靶标 12 行约 2.3s。
- **修复**：`read_property_grid` 工具超时提升到 60s；`run_actions` 中该动作的单步默认超时也提升到 60s，其他动作仍为 15s。
- **验证**：3 步只读批次 `ok=true`、`completed=3`。

### 3.3 OCR 的 `verbatim` 通道

- `read_screen_text(mode=locate)` 仍适合定位，但会误读小字/颜色值。
- `read_screen_text(mode=verbatim)` 使用 PaddleOCR，正确读出 `Screen_1`、`#F8F8F8`、`#B0B0A8`，并返回 `accuracy=verbatim`。
- 结论：逐字核对应使用 `verbatim`；`locate` 只用于点击定位。

### 3.4 elevated broker 无法被 Medium 客户端连接（已修复）

- **现象**：真实 High broker 启动后，Medium 主 daemon 调用 `get_environment`/`launch_or_place_app` 返回 `E_DAEMON_DOWN: Access to the path is denied`；此前用 Medium broker 做的转发测试没有覆盖真实跨完整性场景。
- **根因**：命名管道由 High 进程创建，mandatory label 为 High；仅设置 DACL 不能允许 Medium 客户端写入。
- **修复**：新增 `BrokerPipeFactory`，用带 SACL 的 SDDL 创建管道，把 mandatory label 显式设为 Medium；失败时回退默认管道并记录警告。
- **验证**：Medium 客户端经 High broker 成功执行 `get_environment`、`launch_or_place_app`、`get_ui_tree`、`click_ref`，均返回 `via_broker=true`；真实 CCW 安装器 `Setup.exe → CommonInstall.exe` 可被启动、读树和点击。

### 3.5 Windows 11 打包版 Notepad `place=true` 的已知限制（已加回退）

- **现象**：`launch_or_place_app(place=true)` 对 Windows 11 打包版 Notepad 可能返回 `E_TARGET_OFFSCREEN`；返回的窗口是子进程窗口，应用会恢复自己的位置。
- **修复**：放置失败且目标不是更高完整性时，自动重试最多 3 次“移/缩回工作区”；成功返回 `warnings=["placement_fallback=ensure_on_display"]`，仍失败才抛 `E_TARGET_OFFSCREEN`。
- **验证**：物理屏 `place=true` 返回 `placed=true`；VDD 场景因本机 43 未复测。

### 3.6 `click_ref` 的 `hit_match` 误判（已修复）

- **根因**：`ClickWithVerification` 在点击**之后**重新探测命中元素；属性行被选中后会新建/切换 `Edit`，导致成功点击被误判为点错。另外无效 bounds 会被当成“不包含”，默认 `max_attempts=2` 也永远轮不到 `label`。
- **修复**：以点击前 `ClickView.HitElement` 为主；无效 bounds 返回 `null`；`name+type` 增加几何重叠约束；宽扁 `Custom/DataItem/ListItem/TreeItem` 未显式 `at` 时优先 `label`；每次尝试前刷新 bounds。
- **验证**：`ClickHitTests` 15 个用例通过；`reveal-grid` 回归中行选中正常。

### 3.7 `read_property_grid` 的分页与副作用（已修复）

- **分页**：旧实现先对所有行逐行选中，再 `Skip(row_start)`；`row_start>120` 时永远读不到值。新实现按语义值先确定行和页，只对当前页 reveal；单次最多 reveal 120 行，更大的网格按 ≤120 行分页；靶标分页 `0/6/12/18` 均落在正确行。
- **只读契约**：`reveal=auto` 会注入点击，因此工具改为 `readOnly=false`、`mutates=true`；只读会话自动补 `reveal=never`，`run_actions` 嵌套步骤必须显式 `reveal=never`。
- **安全**：逐行选中前检查 UIPI、交互桌面、前台与点遮挡；失败返回 `row_select_skipped_uipi`/`row_select_foreground_failed`/`row_select_occluded`，不再盲点其他窗口；注入期间暂停光标/焦点护栏。
- **性能**：确定性靶标 12 行约 **2.3s**（旧实现同规模约 13s）；`freshness=stable` + row-select 返回 `stable=false`，不丢值。

### 3.8 `capture_screen` 丢屏快速失败（已实现，实机验证待重启）

- 新增 `wait_for_display_ms`（默认 0）：已有显示丢失时快速返回 `E_DISPLAY_LOST`；正数最多等待自愈；首次调用仍按需挂载。
- 本机 VDD 在测试中进入 43，`--recover-display` 返回 `exit_code=50` 并提示需要重启，因此“禁用 VDD → <1s 失败”的闭环未完成。

### 3.9 值读取读到遮挡窗口文本（已修复）

- **现象**：物理屏模式下目标窗口被遮挡时，`read_property_grid`/`read_element` 的 MSAA/Win32 按点兜底会把遮挡窗口的文本（如 `Chrome Legacy Window`）当成属性值。
- **修复**：MSAA/Win32 前用 `WindowFromPoint` 确认点仍属于目标窗口；否则返回 `point_occluded`，不再返回假值。
- **验证**：`real-property-grid` 30 行不再出现 `Chrome Legacy Window`；最后一行被遮挡时返回 `some_rows_unreadable`。

---

## 4. 评分修订

| 维度 | 原评分 | 复核后 | 依据 |
| --- | ---: | ---: | --- |
| 隔离性 | ★★★★☆ | ★★★★☆ | physical 隔离与归位已验证；虚拟屏 stop 归位已通过（窗口回到 `(25,25)`） |
| 通用性 | ★★★☆☆ | ★★★★☆ | 属性网格、剪贴板、`read_element`、OCR verbatim 均已可用 |
| 可诊断性 | ★★★★★ | ★★★★★ | 错误码/hint/auto_retry/request_id 保持；本次未发现回退 |
| 可靠性 | ★★★☆☆ | ★★★★☆ | daemon 强杀后 787ms 恢复；断连后所有权可被新客户端接管；VDD 100% DPI 下连续 6 次通过，第 7 次前 43。**条件性**：10 次无 43 受驱动/WUDF 限制 |
| 效率 | ★★☆☆☆ | ★★★★☆ | 属性网格一次调用读全；确定性靶标 12 行约 2.3s、500 行约 38.6s。**条件性**：CCW 39 行约 40s 为旧实现数据，新实现未在真实 CCW 复跑 |
| API 设计 | ★★★★☆ | ★★★★☆ | 参数/错误模型一致；VS-015 坐标偏移仍建议走语义路径 |

**新的一句话结论**：

> VSP 的“感知层”已经从“能看、能点、能读标准表格”扩展到“能读传统属性网格、能操作剪贴板、能做高精度 OCR 核对”。剩下的主要问题不是缺少工具，而是坐标点击在个别自绘控件上仍有偏移，以及真实 VDD 在非目标机器上的稳定性；前者已有 `at`/`hit_match`/语义点击兜底，后者需要在目标机做虚拟屏集成测试。

---

## 5. 管理员权限补充复验（2026-12-05 晚）

用户授权管理员权限后，通过 UAC 提权补做了以下场景：

| 项 | 结果 | 证据 |
| --- | --- | --- |
| 真实 VDD 挂载/截图/读树/stop/PnP | **通过（快速路径）** | `DISPLAY9` 1280×720；截图/树成功；stop 217ms；PnP `OK` |
| 设备 43 的 `--recover-display` | **通过** | 恢复前 43、interface=false；恢复后 `Ok`、interface=true，`recovered=true` |
| VS-018 虚拟屏 stop 归位 | **通过** | stop 后窗口矩形 `(25,25)`，回到主屏 |
| Medium 客户端经 elevated broker 驱动 CCW 安装器 | **通过（启动/读树/点击）** | 跟踪到 `CommonInstall.exe`，读到 42 节点，点击“取消”返回 `via_broker=true` |
| UIPI 预检 | **通过** | 提权 Notepad：target=12288、server=8192，返回 `E_UIPI`；截图仍可用 |
| broker kill→restart→重新 attach | **通过** | 杀 High broker 后 2.0s 返回 `E_DAEMON_DOWN`/`broker_lost`；重启 broker 后 `get_environment` 恢复 `via_broker=true`，可再次启动应用 |

### 5.1 2026-12-06 重启后补充

| 项 | 结果 | 证据 |
| --- | --- | --- |
| 单次 VDD 挂载 → UiTarget 启动/放置 → 截图 → 读树 → stop | **通过** | ensure 4256ms；launch 1890ms 且 `placed=true`；capture 4911ms；tree 35 节点；stop 772ms；PnP `OK` |
| 同 daemon 连续挂载/卸载 | **6 次通过，第 7 次前 WUDF host 崩溃** | 100% DPI 下 cycle 0–5 全部 ensure/launch/capture/tree/release 成功；cycle 5 后 PnP `Error`（43）；日志 `error=1291` |
| 43 恢复后冷启动 | **通过** | 43 时 `ensure_display` 630ms 返回 `E_VDD_DEVICE`（不挂起）；`--recover-display` 恢复 `OK` 后冷启动通过 |
| `capture_screen` 丢屏快速失败 | **通过（Debug 可控注入）** | `wait_for_display_ms=0` 11ms 返回 `E_DISPLAY_LOST`；`wait=1000` 5ms；删除测试标记后截图恢复，PnP `OK` |
| CCW 12 行 Custom 属性网格 | **未完成** | Add Device 对话框可通过 UIA 选择设备、`Alt+S` 触发“选择”、点击 `AddToProjectButton`；`EmptyPvcProject` 模板可读取并打开，但只显示工具箱分类（设备/项目/Motor Starters/安全/图形终端），无设备/画面；项目树仍只有 `PV800_App1*`，12 行未验证 |

### 5.2 2026-12-06 产品化补充（本机，允许临时改缩放）

| 项 | 结果 | 证据 |
| --- | --- | --- |
| `read_property_grid` 500 行（`reveal=never`） | **通过** | `reveal-grid --rows=500`：`row_count=500`、`truncated=false`、Prop1…Prop500 无缺失；优化后本机 22s（首次/虚拟化时约 95s）；`row_start=480` 返回 Prop481…Prop500 |
| `read_property_grid` 跨视口 `reveal=auto` | **通过（部分遮挡）** | `auto40` 40/40 值正确；`auto120` 102/120（`row_select_occluded=13`，返回 `row_select_reveal_partial`）；`row_start=120/480` 各 20/20；不再按 runtime id 拼接错值 |
| DPI 矩阵 100/125/150/175/200% | **通过** | DPI 96/120/144/168/192；Submit 按钮 bounds 随缩放变化；bounds 中心 `click(channel=input)` 均命中 `Submit`，`verified=true`，点击回执文件生成；结束后恢复 175% |
| `IVddIo` 测试缝 | **通过** | 注入卡死 IOCTL：调用有界返回、`IsFaulted=true`、`LastIoError=258`；故障后 `Update` 不再发起 IOCTL；2 个单测通过 |
| VDD 43 错误边界 | **通过** | 43 状态下 `ensure_display` 630ms 返回 `E_VDD_DEVICE`；`--recover-display` 恢复 `OK`；恢复后单次冷启动通过 |
| 确定性 500 行滚动 | **通过** | `reveal=never` 自动 ScrollPattern 从顶部逐页累计；页数写入 `row_select_autoscroll_pages`；超出页返回 `row_start` 切片 |
| Notepad 混合 DPI 回退 | **通过（workaround）** | 175% + VDD：`place=true` 仍 `E_TARGET_OFFSCREEN`（强制还原最小化窗口再放置会触发 VDD 43）；`place=false` + `ensure_on_display(mode=move)` → VDD `1920,0,1280×720`，`on_display=true`、`moved=true`，PnP `OK` |

### 仍未完成

| 项 | 原因 / 后续 |
| --- | --- |
| 连续 10 次挂载/卸载无 43 | 100% DPI 下同 daemon 连续 6 次通过；第 7 次前 WUDF host 崩溃（error=1291）→ 43；本机驱动/环境边界 |
| 本机 VDD 当前状态 | 43 后 `--recover-display` 已恢复为 `OK`；当前 DPI 已恢复 175% |
| CCW 安装器全流程重装 | 只验证了启动、读树、点击取消，未完成语言/许可/路径/组件选择，避免改动已安装 CCW |
| CCW 12 行 Custom 属性网格 | Add Device 对话框可通过 UIA 选择设备、`Alt+S` 触发“选择”、点击 `AddToProjectButton`；`EmptyPvcProject` 模板可读取并打开，但只显示工具箱分类，无设备/画面；项目树仍只有 `PV800_App1*`，12 行未验证 |
| Windows 11 打包版 Notepad `place=true`（混合 DPI + VDD） | 175% + VDD 仍 `E_TARGET_OFFSCREEN`；强制还原最小化窗口再放置会触发 VDD 43，不建议。`place=false` + `ensure_on_display(mode=move)` 可归位（`on_display=true`、`moved=true`），PnP `OK` |
| VS-015 坐标偏移根因 | DPI 矩阵已验证“UIA bounds → 输入点击”在 100%～200% 均命中；剩余风险是自绘控件/列分隔线，已用 `at=label/value` 与 `click_ref` 兜底 |
| `read_property_grid` 跨视口取值 | `reveal=auto` 已能滚动到 `row_start` 并逐视口 reveal；遮挡行可能 `row_select_reveal_partial`（auto120 102/120），非滚动网格仍返回 `reveal_limited`；500 行标签用 `reveal=never` 约 22s |

---

## 6. 复现与证据

```powershell
dotnet build VScreenPilot.slnx -c Debug
dotnet test VScreenPilot.slnx -c Debug --no-build
# 468 unit + 24 contract

node scripts/check-docs-links.mjs
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/check-doc-facts.ps1
```

本次临时复现脚本位于：

- `C:\Users\yangheran\AppData\Local\Temp\opencode\vsp\ccw_props_modes.py`（属性网格多模式读取）
- `C:\Users\yangheran\AppData\Local\Temp\opencode\vsp\ccw_remaining_features.py`（分页/快照/run_actions/read_element）
- `C:\Users\yangheran\AppData\Local\Temp\opencode\vsp\ccw_daemon_down.py`（daemon 强杀恢复）
- `C:\Users\yangheran\AppData\Local\Temp\opencode\vsp\ccw_ownership.py`（断连所有权）
- `C:\Users\yangheran\AppData\Local\Temp\opencode\vsp\ccw_ensure_display.py`（离屏归位）
- `C:\Users\yangheran\AppData\Local\Temp\opencode\vsp\ccw_ocr.py`（locate/verbatim）
- `...\vdd_fast.py` / `...\vdd_cycles.py`（真实 VDD 快速路径与连续启停）
- `...\recover_display.py`（管理员 `--recover-display`）
- `...\broker_install_test.py` / `...\broker_install_click.py`（High broker + 真实安装器）
- `...\broker_restart_test.py`（broker 被杀/重启）
- `...\uipi_test.py`（提权目标 UIPI 预检）
- `...\reveal_grid_test.py` / `...\reveal_page_test.py`（确定性 reveal-grid 与分页）
- `...\propgrid_real_test.py`（真实 WinForms PropertyGrid）
- `...\place_test.py`（place=true 物理屏）
- `...\capture_fast_test.py`（丢屏快速失败；本机 VDD 触发 43）
- `...\dpi_matrix_test.py`（100/125/150/175/200% DPI 中心点击矩阵）
- `...\reveal_grid_500b.py` / `...\reveal_grid_page_500.py`（500 行与 `row_start` 分页）
- `...\reveal_grid_cross_view.py`（跨视口 `auto40`/`auto120`/`row_start=120/480`）
- `...\vdd_cycles_v2.py` / `...\vdd_cold_once.py`（VDD 连续循环、43 后冷启动）
- `...\ccw_props_retry.py`（CCW 新建项目/Add Device 复跑）
- `tools/TestTool/targets/UiTarget`（`real-property-grid` / `reveal-grid` 模式）
- `tests/VScreenPilot.Tests.Unit/VddIoFaultTests.cs`（`IVddIo` 故障注入单测）

这些是临时验证脚本，不属于产品代码；关键场景应继续固化为正式集成测试。

---

## 7. 验证级别说明

本文的“已修复”按以下级别标注，避免把不同强度的证据混为一谈：

| 级别 | 含义 | 可宣称的范围 |
| --- | --- | --- |
| L1 源码确认 | 工具 schema、handler、错误码与契约已存在并可编译 | 只能说明“能力已实现” |
| L2 单元/契约测试 | `tests/` 下有对应回归用例并通过 | 说明“纯逻辑/契约正确” |
| L3 确定性靶标 | `UiTarget --mode=reveal-grid/real-property-grid` 等可控目标通过 | 说明“工具链路可用”，不等同真实应用 |
| L4 真实应用 | 在真实 CCW/记事本等应用上实机通过 | 说明“该应用场景可用” |
| L5 目标机/长稳 | 目标机、目标 DPI、连续启停/长任务通过 | 说明“可交付验收” |

对照结果：

| 编号 | 当前级别 | 缺口 |
| --- | --- | --- |
| VS-001 | L1+L2+L3，部分 L4 | 真实 CCW 25～39 行未在新实现上复跑；500 行确定性靶标已通过 |
| VS-002 | L1+L2+L4 | — |
| VS-003 | L1+L4 | 输入工具仍需显式 `ensure_on_display`；读取路径已不要求 on-display |
| VS-004 | L1+L2+L4 | — |
| VS-005 | L1+L2+L4 | — |
| VS-006 | L1+L2+L4 | — |
| VS-007 | L1+L2+L4 | — |
| VS-008 | L1 | — |
| VS-009 | L1+L4 | — |
| VS-010 | L1+L2+L3 | 真实 CCW 12 行未复跑 |
| VS-011 | L1+L4 | 文档级 ready 仍未建模 |
| VS-012 | L1+L3；locate 为部分 | locate 小字仍误读；verbatim 依赖 PaddleOCRSharp |
| VS-013 | L1+L4 | — |
| VS-014 | L1+L2+L4 | — |
| VS-015 | L1+L4（100%～200% DPI 矩阵） | 自绘控件/列分隔线仍建议用 `at=label/value` 或 `click_ref` |
| VS-016 | L1+L4 | — |
| VS-017 | L1+L4 | — |
| VS-018 | L1+L4 | — |
