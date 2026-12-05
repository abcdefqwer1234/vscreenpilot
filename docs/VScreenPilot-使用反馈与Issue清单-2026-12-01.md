# VScreenPilot 使用反馈与 Issue 清单

> **2026-12-05 复核**：VS-001～VS-018 的实机复核结果与评分修订见 [`VScreenPilot-使用反馈复核-2026-12-05.md`](VScreenPilot-使用反馈复核-2026-12-05.md)。本文原始评价与证据保留，作为历史记录。

> **提交对象**：VScreenPilot v0.4.0
> **反馈日期**：2026-12-01
> **反馈人**：AI 调试代理（以"专业用户"身份，在一台真实生产用 Windows 工作站上完成一次完整任务后提交）
> **工具定位（本文评价基准）**：**不影响用户视觉的通用调试工具** —— 在独立虚拟屏里接管目标应用，让 AI/自动化在后台完成"看、点、读、验"，不打断用户当前桌面。
> **测试任务**：对一个 Rockwell CCW（Connected Components Workbench 23，VS Shell + WinForms 混合的经典桌面应用）的 PanelView 800 HMI 工程做**只读**静态审查：5 个画面 / 181 个控件 / 48 张多态状态表 / 5 个配置标签页。
> **本文不含**：完整操作时间线（按提交要求略去）。所有评价、反馈、建议均在条目内附证据。

---

## 0. 测试背景与方法（非时间线）

| 项 | 内容 |
|---|---|
| 被测应用 | CCW 23.00（主窗口 1920×1032，WinForms PropertyGrid + Visual Studio Shell 外壳） |
| 虚拟屏 | `\\\\.\\DISPLAY9`，1920×1080，位于主屏右侧 (2560,0)，DPI 96（`get_environment` 返回） |
| 主屏 | 2560×1600 |
| 任务规模 | 5 屏共 181 个对象；每个对象读 25~39 条属性；48 张状态表逐行读取（每行 20 列） |
| 约束 | 全程只读：不得修改工程、不得让工程出现"未保存"星号 |
| 使用方式 | 通过本地 stdio 桥接调用 VSP 的 MCP 工具（因本会话 OpenCode 侧 MCP 连接中断，见 VS-006） |
| 辅助手段 | 属性值用"点标签格 + Ctrl+C + 外部 PowerShell 读剪贴板"；状态表用对话框 Ctrl+A/C 整表复制；标准表格用 `get_ui_tree` 读 DataItem |

> 说明：任务本身是"读得多、操作少"的审查型任务，这恰好是"通用调试工具"最典型的用途之一，因此本文的结论对该定位有直接参考价值。

---

## 1. 整体评价

### 1.1 评价维度（对齐"不影响用户视觉的通用调试工具"）

| 维度 | 含义 |
|---|---|
| 隔离性 | 是否真的在独立屏幕里工作，不碰用户桌面 |
| 通用性 | 对常见桌面技术栈（WinForms、WPF、浏览器、Java）是否都能"看和读" |
| 可诊断性 | 出错时能否快速判断"是工具、是应用、还是用法" |
| 可靠性 | 长任务中能否持续可用（daemon、所有权、断线恢复） |
| 效率 | 批量任务的时间成本 |
| API 设计 | 参数、返回值、错误模型是否一致、可预期 |

### 1.2 总评分

| 维度 | 评分 | 依据（证据见后文条目） |
|---|---:|---|
| 隔离性 | ★★★★☆ | 虚拟屏独立存在、截图只取虚拟屏区域；但停止 daemon 时窗口会留在被移除的屏上（VS-018） |
| 通用性 | ★★★☆☆ | 标准表格、树、按钮很好；**传统属性网格的值完全读不到**（VS-001），而这类控件在老桌面软件里极常见 |
| 可诊断性 | ★★★★★ | 错误码/hint/retryable/request_id 齐全，`get_environment` 能看到客户端、租约、前台窗口 |
| 可靠性 | ★★★☆☆ | daemon 崩溃后工具消失且调用挂起（VS-006）；所有权残留（VS-007）；快照不刷新（VS-005） |
| 效率 | ★★☆☆☆ | 每对象 25~39 行属性 = 25~39 次"点击+复制"，181 对象时只能靠外部脚本驱动；`run_actions` 不能夹带读取（VS-014） |
| API 设计 | ★★★★☆ | 参数校验严格、结构统一；但键盘参数是字符串（VS-016）、错误信息自身有错（VS-008） |

### 1.3 一句话结论

**VScreenPilot 的"感知层"（截图、OCR、树、标准表格、元素引用、错误模型）明显优于手写脚本，是合格的"通用调试眼睛和手"；但它在"传统属性网格"和"只能复制的值"这两类场景上缺少读取通道，批量审查任务仍需外挂脚本配合，效率与通用性因此打了折扣。**

---

## 2. 值得肯定的能力（每条附证据）

### 2.1 虚拟屏隔离确实成立

**评价**：完全符合"不影响用户视觉"的设计目标。

**证据**

```
get_environment →
"virtual_display": {"enabled": true, "owned": true, "device": "\\\\.\\DISPLAY9",
                    "x": 2560, "y": 0, "width": 1920, "height": 1080,
                    "dpi": 96, "scale_percent": 100, "lifetime": "host_session"}
"primary": {"x": 0, "y": 0, "width": 2560, "height": 1600}
```

整个审查过程中，所有截图、窗口、应用都在 (2560,0) 起的虚拟屏内，主屏未被占用；`capture_screen` 的默认区域也正好是虚拟屏。

---

### 2.2 元素引用（ref）模型好用，避免了自己算坐标

**评价**：比"坐标驱动"稳，也比"每次重新遍历"省事。

**证据**

```
find_element {name:"画面", control_type:"TreeItem"} →
  {"count":1,"elements":[{"name":"画面","control_type":"TreeItem","ref":"e112",
   "bounds":{"x":2643,"y":812,"width":28,"height":24}}]}

invoke_element {ref:"e112", pattern:"expand"} → ok
invoke_element {ref:"e116", pattern:"select"} → ok
```

同一 ref 可直接复用于 `get_element_text` / `invoke_element`。

---

### 2.3 错误模型专业，排障方向明确

**评价**：这是该工具最突出的优点之一，接近商业级。

**证据**

```
{"code":"E_NO_TARGET",
 "message":"没有已接管的应用窗口，请先 launch_or_place_app",
 "hint":"没有存活的目标应用；先 launch_or_place_app 或检查目标是否已退出",
 "stage":"resolve","retryable":true,"request_id":"5ae6b970c23a"}
```

```
{"code":"E_ELEMENT_DISABLED","message":"控件已禁用，拒绝触发",
 "details":{"ref":"e260","element":{"name":"文档生成器",...}}}
```

每条错误都带"下一步该做什么"，且 `retryable` 能区分"可重试"与"用法错误"。

---

### 2.4 参数校验严格，拒绝静默失败

**评价**：对 AI 调用方尤其重要——写错参数不会"看起来成功"。

**证据**

```
{"code":"E_INVALID_ARG","message":"未知参数 max_until",
 "details":{"path":"max_until",
   "allowed":["path","window","args","wait_ms","new_instance",
              "ensure_document","pid","hwnd","place","maximize",
              "on_no_window","lifecycle","fit"]}}
```

---

### 2.5 操作有可观测回执（observe）

**评价**：能判断"到底点没点进去"，这是桌面自动化里最值钱的能力之一。

**证据**

```
click {x:4180,y:444,mode:"input"} →
 "observed":{"changed":true,"ratio":0.2031,"threshold":0.005,
             "grid":16,"before":"3106e899d9fd842b","after":"244cc17961b4c2b4"},
 "hit_element":{"name":"名称","control_type":"Custom",...}
```

对比：同一类点击在未聚焦时返回 `changed:false, ratio:0`，直接暴露"没生效"。

---

### 2.6 截图支持区域裁剪与放大，适合小字核对

**评价**：比全屏截图实用得多，裁剪后信息密度更高，也更省传输量。

**证据**

```
capture_screen {region:{x:4100,y:140,width:380,height:400}} →
  {"x":4100,"y":140,"width":380,"height":400,"scale":1,"png_bytes":26517}

capture_screen {region:{x:2750,y:280,width:420,height:80}, scale:2} →
  成功放大 2 倍，可清楚读出"有效性： 真 / 版本： 8.012"
```

---

### 2.7 标准表格可以整表读取（这是最高效的路径）

**评价**：对真正的 DataGridView 类表格，体验很好。

**证据**

报警页 17 行 × 16 列，`get_ui_tree(max_depth:2, max_nodes:400)` 一次取全：

```
行 0: 1 | 急停/锁存（码 1） | 确认=True 显示=True | 触发器=g_HMI_AlarmCode
行 1: 16 | 设备忙（码 16） | 确认=True 显示=True | 触发器=g_HMI_AlarmCode
…
行 16: 18 | 产线未清空（码 18） | 确认=True 显示=True | 触发器=g_HMI_AlarmCode
```

`get_element_text` 对单元格也有效：

```
get_element_text {ref:"e19132"} → {"text":"急停/锁存（码 1）","length":10}
```

---

### 2.8 多态状态对话框可用"整表复制"，一次拿到 20 列 × 27 行

**评价**：这是本次任务能完成的关键（属性值读不到时，状态表反而是最完整的）。

**证据**

```
对"状态"对话框：Ctrl+A → Ctrl+C →
27 行 × 20 列，例如：
STATE  2  32768  背景色  16316664  绘制中  16316664  SimSun  16 …
STATE  8  192    背景色  16316664  已中止  16316664  SimSun  16 …
```

---

### 2.9 只读/破坏性护栏

**评价**：对"审查类"任务非常友好，降低了误改风险。

**证据**

- 工具集内有 `--read-only` 会话选项、`allow_destructive` 参数（`close_tab`/`click` 等均带）。
- 本次全程只读，最终工程文件未变：

```
PVc Project/PV800_App1.cha：35258 字节，LastWriteTime 2026-12-01 18:58:58（早于审查开始）
工程树节点：无 "*"（多次 find_element 校验）
```

---

### 2.10 daemon 复用与屏幕租约

**评价**：多客户端/多次调用时不会互相抢鼠标。

**证据**

```
"screen_lease": {"held":true,"holder_client_id":"c1","holder_tool":"get_environment",
                 "held_ms":16,"expires_in_ms":59984,"active_calls":1,"wait_ms":0}
"clients":[{"id":"c1","name":"mcp","connected_at":"…","holds_lease":true}]
```

---

## 3. Issue 清单

> 分级：**P0** = 阻断"通用调试"任务；**P1** = 严重影响可用性/可靠性；**P2** = 易用性/一致性问题。

> **复核状态速查（2026-12-06）**：以下为当前源码/测试结论，详细证据见 [`VScreenPilot-使用反馈复核-2026-12-05.md`](VScreenPilot-使用反馈复核-2026-12-05.md)。验证级别 L1～L5 见该文 §7。

| 编号 | 复核状态 | 验证级别 | 说明 |
| --- | --- | --- | --- |
| VS-001 | 已修复 | L1+L2+L3，部分 L4 | 500 行靶标通过；真实 CCW 25～39 行待复跑 |
| VS-002 | 已修复 | L1+L2+L4 | — |
| VS-003 | 已修复 | L1+L4 | 输入工具仍需显式归位；读取路径已不要求 on-display |
| VS-004 | 已修复 | L1+L2+L4 | — |
| VS-005 | 已修复 | L1+L2+L4 | — |
| VS-006 | 已修复 | L1+L2+L4 | daemon 自动重启/快速失败 |
| VS-007 | 已修复 | L1+L2+L4 | orphan 接管 + `takeover`/`attach_only` |
| VS-008 | 已修复 | L1 | 错误文案已更正 |
| VS-009 | 已修复 | L1+L4 | `root_reason=auto_main` |
| VS-010 | 已修复（代码+靶标） | L1+L2+L3 | 真实 CCW 12 行待复跑 |
| VS-011 | 已修复 | L1+L4 | `wait_for` 的 `ready`/`ui_idle`/`element_stable`/`element_value` |
| VS-012 | 部分/替代修复 | L1+L3 | locate 仍误读；verbatim 依赖 PaddleOCRSharp |
| VS-013 | 已修复 | L1+L4 | `read_element` 一次读全状态 |
| VS-014 | 已修复 | L1+L2+L4 | `run_actions` 支持读取步骤与 `as`/`collect` |
| VS-015 | 已修复（DPI 矩阵） | L1+L4 | 100%～200% 中心点击均命中；自绘控件建议语义点击 |
| VS-016 | 已修复 | L1+L4 | `keys` 数组/`sequence`/`hold_ms` |
| VS-017 | 已修复 | L1+L4 | 默认 `close_on_release=false` |
| VS-018 | 已修复 | L1+L4 | stop 前归位主屏 |

### VS-001【P0】传统属性网格（PropertyGridView）的值完全读不到

- **现象**
  1. 属性网格的"行"能枚举出来（`find_element` 返回 25~39 个 `Custom` 元素，name = `名称`/`宽`/`高`/`状态`…），但没有可读的值通道。
  2. `get_element_text` → `E_PATTERN_UNSUPPORTED`。
  3. `read_table` → `E_ELEMENT_NOT_FOUND`（"表格没有可读行"）。
  4. 直接枚举 `PropertyGridView` 的子元素数为 0。
- **复现**
  1. 打开任意 HMI 画面，选中一个控件；
  2. `find_element {control_type:"Custom", all:true}` → 得到行元素；
  3. 对行元素调用 `get_element_text`；
  4. 对属性窗口调用 `read_table`。
- **证据**

```
get_element_text {ref:"e209"} →
{"code":"E_PATTERN_UNSUPPORTED",
 "message":"该控件不支持 TextPattern/ValuePattern，无法读取文本",
 "details":{"ref":"e209","element":{"name":"名称","control_type":"Custom",
            "class_name":"","focusable":true}}}

read_table {root_ref:"e282"} →
{"code":"E_ELEMENT_NOT_FOUND",
 "message":"表格没有可读行（provider 未暴露 Grid/Table/DataItem，或 row_start 已越过末尾）",
 "details":{"name":"属性窗口","row_start":0},
 "hint":"改用 find_element(all=true) 读 DataItem 的 value，或减小 row_start"}
```

实测：`PropertyGridView` 的 UIA 子元素数为 0；只有 `find_element(control_type:"Custom")` 能看到行标签。

- **影响**
  - 读一个对象的 30 条属性 = 30 次"点击标签格 → Ctrl+C"，且**必须依赖外部脚本读剪贴板**（见 VS-002）。
  - 181 个对象的审查任务，单属性读取就产生数千次鼠标/键盘动作，效率与稳定性都不可接受。
  - 这直接削弱了"通用调试工具"的通用性：老式 WinForms/MFC 软件的属性面板大量使用这种控件。
- **期望**
  - `read_table` 支持这类"行/标签 + 值"结构（或回退到可访问性接口）；
  - 新增 `dump_element_properties`：一次返回 `name/label/value/role/toggle/enabled`；
  - 若确实无法读取，错误信息应显式给出"该控件不支持读取，建议改用剪贴板方案"。

---

### VS-002【P0】没有剪贴板原语

- **现象**：25 个工具中没有任何 clipboard 相关能力（读取/写入/等待变化）。
- **复现**：`tools/list` 查看全部工具名。
- **证据**

```
25 个工具：assert_region, capture_screen, click, click_ref, click_text,
close_tab, find_element, gesture, get_element_text, get_environment,
get_log, get_processes, get_ui_tree, invoke_element, launch_or_place_app,
lease_input, list_windows, match_visual, press_keys, read_screen_text,
read_table, release_environment, run_actions, run_script, select_tab,
set_display, set_element_value, snapshot, type_text, wait_for
```

本次不得不额外写一个 PowerShell 脚本专门"点标签格 → Ctrl+A/C → 读剪贴板"，再用 HTTP 把结果传回编排脚本。

- **影响**
  - 对"值只能靠复制"的应用（CCW、部分 MFC/老 WinForms、某些 Java 应用），工具无法独立完成任务；
  - 与"通用调试工具"的定位冲突：通用性被"没有剪贴板"卡住；
  - 只能靠外部程序读剪贴板，还会引入剪贴板时序竞争（读到上一条/空值）。
- **期望**
  - `read_clipboard` / `write_clipboard` / `wait_for_clipboard_change(timeout_ms)`；
  - 返回"是否变化 + 变化后的文本 + 序列号"。

---

### VS-003【P1】目标窗口必须停留在虚拟屏内，而应用自己会"搬走"窗口

- **现象**：CCW 被激活时会恢复自己的窗口布局，窗口从 (2560,0) 跳到主屏 (1280,0) 1280×776；此后所有 VSP 调用报 `E_TARGET_OFFSCREEN`；用外部手段搬回虚拟屏后，下一次激活又被搬走，形成拉锯。
- **复现**
  1. 把 CCW 窗口 `MoveWindow` 到 (2560,0,1920,1032)；
  2. 触发一次"激活"（点击标题栏/再次 launch）；
  3. 窗口回到 (1280,0)；
  4. 调用 `find_element` → 报错。
- **证据**

```
GetWindowRect：2560,0,4480,1032  →  激活后  1280,0,2560,776

find_element → {"code":"E_TARGET_OFFSCREEN",
 "message":"find_element 的目标窗口已不在虚拟屏内，请重新调用 launch_or_place_app",
 "details":{"hwnd":591158,
            "bounds":{"x":1280,"y":0,"width":1280,"height":776},
            "display":{"x":2560,"y":0,"width":1920,"height":1080}},
 "hint":"目标窗口不在虚拟屏内；先 launch_or_place_app 归位","stage":"window…"}
```

- **影响**
  - 对"会持久化窗口布局"的 IDE（VS、CCW、Eclipse、IntelliJ）几乎必然遇到；
  - 用户必须外部干预（写 Win32 MoveWindow）才能继续，AI 代理无法自愈；
  - 错误提示指向 `launch_or_place_app`，但该动作本身又会触发应用恢复布局，形成死循环。
- **期望**
  - 新增 `ensure_on_display`（把窗口搬回虚拟屏并校验，返回是否成功）；
  - `E_TARGET_OFFSCREEN` 时自动尝试纠正一次；
  - 或者：允许"窗口不在虚拟屏也能做纯 UIA 读取"，只对截图/OCR 要求虚拟屏。

---

### VS-004【P1】`get_ui_tree` 静默截断，且深度参数与结果不符合直觉

- **现象**：同一个 DataGridView：
  - `max_depth:3, max_nodes:900` → `nodes:267, truncated:true, truncated_reason:"time_budget"`，最后 2~3 行缺失；
  - `max_depth:2, max_nodes:400` → `nodes:307, truncated:false`，17 行完整。
- **复现**：对报警表分别用上述两组参数调用 `get_ui_tree`。
- **证据**

```
第一次：{"nodes":267,"truncated":true,"truncated_reason":"time_budget",
        "ref_capacity":2048,"visited":267}
第二次：{"nodes":307,"truncated":false}  → 17 行 × 16 列齐全
```

- **影响**
  - 批量读取时会"少读几行而不知道"（尤其状态表、报警表），且截断提示只在返回字段里，容易被忽略；
  - 参数越"深"反而越容易失败，用户无法建立稳定心智模型。
- **期望**
  - 提供 `time_budget_ms` 参数；
  - 支持分页（`row_start` / `cursor`）；
  - 截断时在 `content` 文本里也明确警告，并说明缺了哪些节点。

---

### VS-005【P1】快照不刷新，导致读到"上一个对象"的数据

- **现象**：切换选中对象后，`find_element(..., new_snapshot:true)` 仍返回上一个对象的属性行（名称/宽/高属于上一个对象）；必须"点对象 → 点首行 → Ctrl+Home → 再次取行"才能对齐。
- **复现**
  1. 选中对象 A，读取属性；
  2. 选中对象 B，立即 `find_element(control_type:"Custom", new_snapshot:true)`；
  3. 返回的行名与 A 相同，值是 A 的值。
- **证据**

```
对象实际尺寸 88×48，但读到：
  宽 = 688   （= 上一个对象 ind_Mode 的宽）
  名称 = 688 （应为 txt_TitleHome）

重试日志（外部编排脚本）：
  retry obj2 (名称='688' last='txt_TitleHome')
  retry obj6 (名称='30' 宽='g_Total_Finished' want=256)
```

- **影响**
  - 数据错位是"最贵的错误"：看起来成功，实际全错；
  - 必须额外写"再读一遍校验"的逻辑，进一步拉低效率。
- **期望**
  - `find_element` 支持 `invalidate_subtree:true` 或新增 `refresh_element`；
  - 或在返回里给出 `snapshot_age_ms`/`generation`，让调用方判断新鲜度。

---

### VS-006【P1】daemon 崩溃后工具消失，且调用挂起（不是快速失败）

- **现象**
  1. 服务端日志：`mcp transport error server=vscreenpilot error="MCP server process exited with code 3: VScreenPilot: 虚拟显示已断开，daemon 退出"`；
  2. 此后 MCP 工具从会话中消失；
  3. 外部客户端对已失效端口发请求时**挂住十几分钟**，而不是立刻报错。
- **复现**：长任务运行中 daemon 退出（本次为异常退出），随后继续调用工具/HTTP。
- **证据**

```
opencode.log：
level=WARN … message="mcp transport error" server=vscreenpilot
error="MCP server process exited with code 3: VScreenPilot: 虚拟显示已断开，daemon 退出"

进程列表：无 VScreenPilot / 无 node 桥接进程
后续调用：客户端等待超时（超过 10 分钟无响应）
```

- **影响**
  - 长任务（小时级）必须人工重启应用才能恢复，无法自愈；
  - "挂起"比"报错"更糟：AI 代理会误判为"应用忙"，继续等待。
- **期望**
  - daemon 退出后 MCP server 自动重启并重新注册工具；
  - 客户端调用立即失败并返回 `E_DAEMON_DOWN`；
  - `get_environment`/`--cli status` 能提前反映 daemon 健康状态。

---

### VS-007【P1】客户端断开后应用所有权残留（`E_APP_OWNED`）

- **现象**：一次性客户端启动应用后断开，新客户端接管同一窗口时报"窗口属于另一个客户端（client=c3）"，而该客户端已不存在；只能关闭应用重开。
- **复现**：用短连接客户端 `launch_or_place_app`，进程退出后再用新客户端 `launch_or_place_app {pid,hwnd}`。
- **证据**

```
{"code":"E_APP_OWNED",
 "message":"窗口属于另一个客户端（client=c3）",
 "details":{"hwnd":197944,"pid":11256,"owner_client_id":"c3","owner_cwd":null},
 "hint":"让该客户端 release_environment，或为当前客户端启动一个独立实例"}
```

- **影响**
  - 会话重连/多代理协作时必然踩到；
  - 与“不影响用户”相反：用户得手动重启应用。
- **期望**
  - 客户端断开即释放所有权（或设置 TTL）；
  - `launch_or_place_app` 增加 `attach_only:true`（只接管、不移动、不关闭）；
  - 提供 `release_environment` 的跨客户端回收能力。

---

### VS-008【P2】错误信息本身写错：`wait_ms` 上限提示成"需要 <=（收到 Number）"

- **现象**：传 `wait_ms:90000` 被拒，但 message 把"超上限"描述成"类型不符"。
- **证据**

```
{"code":"E_INVALID_ARG",
 "message":"参数 wait_ms 需要 <=（收到 Number）",
 "details":{"path":"wait_ms","expected":"<=","actual":"Number",
            "expected_value":"60000","actual_value":"90000"},
 "hint":"修正类型/取值后重试；嵌套字段不会被静默忽略"}
```

- **影响**：误导调用方去改类型，而不是改数值。
- **期望**：`message` 写成"参数 wait_ms 需 ≤ 60000（收到 90000）"。

---

### VS-009【P2】`get_ui_tree` 默认 root 解析错误，返回无关小窗

- **现象**：不传 `root` 时，返回一个 471×147 的 Pane "Connected Components Workbench"，`nodes:1`，而不是主窗口树。
- **复现**：`get_ui_tree {interactive_only:false, max_depth:5, max_nodes:800}`。
- **证据**

```
{"root_ref":"e131",
 "tree":{"ref":"e131","control_type":"Pane","name":"Connected Components Workbench",
         "bounds":{"x":2560,"y":0,"width":471,"height":147}},
 "nodes":1,"visited":0,"pruned":0,"truncated":false}
```

传 `pid` 后仍返回同一棵"小窗树"。

- **影响**：调用方拿不到预期结构，只能反复试 `pid`/`hwnd`/`root`。
- **期望**：默认 root = 已接管的主窗口；或在返回里给出"为何选了这个 root"。

---

### VS-010【P2】`click_ref` 对部分元素（Custom 行）不可用

- **现象**：对属性行元素调用 `click_ref` 连续失败（4 个对象），只能退回"坐标点击"。
- **证据**（外部编排日志）

```
[1/40] 0,36 688x48 -> <click-fail> rows=25
[2/40] 0,36 88x48  -> <click-fail> rows=34
[3/40] 0,96 256x30 -> <click-fail> rows=25
```

- **影响**：失去"引用定位"的最大优势，重新依赖坐标（并引入 VS-015 的偏差问题）。
- **期望**：失败时自动回退"点元素中心 + 回报所用方式"；或明确说明"该元素不支持引用点击"。

---

### VS-011【P2】没有"等待就绪"原语

- **现象**：`launch_or_place_app` 返回 `document_ready:null, document_ready_reason:"not_modeled"`；应用加载 15 s+，只能固定 `sleep`。
- **证据**

```
{"launched":true,"hwnd":458832,"pid":11904,
 "title":"MyPLCProject - Connected Components Workbench Standard Edition",
 "document_ready":null,"document_ready_reason":"not_modeled",
 "bounds":{...},"warnings":["窗口已缩到虚拟屏 1920×1048 内"]}
```

- **影响**：等短了操作失败，等长了浪费时间；批量任务里不可控。
- **期望**：`wait_for_window_ready` / `wait_for_document`（可指定标题、控件出现、进程 CPU 空闲等条件）。

---

### VS-012【P2】OCR 精度不足，不能作为逐字核对依据

- **现象**：中文错字、数字误识。
- **证据**

```
read_screen_text →
"图 形 终 赫 - 常 规"        （实际：图形终端 - 常规）
"1g2 ． 158 ． 1 ． 99"        （实际：192.168.1.99）
"AIIen-Bradley M i “ 08 CIP"  （实际：Allen-Bradley Micro800 CIP）
```

- **影响**：只能辅助定位，不能用于"逐条文本核对"；本次最终靠截图人工确认。
- **期望**：提供置信度、语言/DPI 选项，或明确标注"仅用于定位，不保证逐字准确"。

---

### VS-013【P2】没有"一次读全控件状态"的能力

- **现象**：复选框状态、控件是否可用、当前值需要多次调用；部分控件（报警页"装载时清除历史"复选框）完全读不到，只能靠截图看。
- **证据**

```
find_element {control_type:"Table"} → 只有属性窗口和 DataGridView；
复选框无对应可读工具；最终用截图确认"未勾选"。
```

- **期望**：`dump_element_properties(ref)` 返回 `name/value/toggle/enabled/visible/bounds`。

---

### VS-014【P2】`run_actions` 只能"执行"，不能"边执行边读"

- **现象**：批量步骤只能点击/输入，无法插入"读元素/读剪贴板"再返回结果，因此"181 对象 × 30 属性"无法在一次调用里完成。
- **证据**：`run_actions` 的 `steps` 只接受动作类工具；本次最终改为"外部脚本 + HTTP 循环"，每次读值都有一到两次往返。

- **影响**：往返开销成为瓶颈（单次 `find_element` 约 0.3~2 s）；效率评分见 §1.2。
- **期望**：允许步骤返回读取结果（数组），或提供"批量读取"专用工具。

---

### VS-015【P2】坐标体系不一致，容易点偏

- **现象**：工具坐标是虚拟桌面绝对坐标，但部分元素返回的 bounds 与实际渲染位置有十几像素偏差；按返回坐标点击会点到上一行/工具栏。
- **证据**

```
find_element 返回：行"动画" y=188（中心 197）
截图实测：该行文字中心约在 y=204
点击 (4176,197) → observed.changed=false（没选中）
点击 (4180,444)（名称行）→ changed=true, ratio=0.2031（命中）
```

- **影响**：点错行 → 读到错值；与 VS-005 叠加时很难定位原因。
- **期望**：统一说明坐标含义；点击后回报实际命中元素（已有 `hit_element`，可强化为"命中与预期是否一致"）。

---

### VS-016【P2】`press_keys` 参数语义不统一

- **现象**：`keys` 只接受字符串，传数组被拒；组合键写作 `"Ctrl+End"`，但序列、长按、按住时长的表达方式没有文档化。
- **证据**

```
press_keys {keys:["Enter"]} →
{"code":"E_INVALID_ARG","message":"参数 keys 需要 string（收到 Array）"}
```

- **影响**：调用方需要试错；长按类操作（本任务中"长按左 7"等语义）无法表达。
- **期望**：支持数组（`["Ctrl","End"]`）与 `hold_ms`，并给出示例。

---

### VS-017【P2】`close_on_release` 默认行为有风险

- **现象**：`launch_or_place_app` 返回 `close_on_release:true`；客户端断开时应用可能被关闭。对"调试对象"而言这是破坏性的。
- **证据**

```
{"launched":true,"new_instance":true,"reused":false,"maximized":false,
 "close_on_release":true,"hwnd":197944,"pid":11256,...}
```

- **影响**：调试会话中断时目标应用被关，未保存的工作可能丢失；与"不影响用户"的目标冲突。
- **期望**：默认 `false`；如需关闭，显式 `release_environment {on_dirty:"ask"}`。

---

### VS-018【P2】停止 daemon 后，位于虚拟屏上的应用窗口"消失"

- **现象**：`--cli stop` 后虚拟屏被移除，原本位于 (2560,0) 的应用窗口随之不可见（截图只剩桌面），用户找不到窗口。
- **证据**

```
stop 后 capture_screen → 仅桌面壁纸（原 CCW 窗口区域为空白）
（本次通过先 MoveWindow 回主屏 (80,60) 才安全收尾）
```

- **影响**：调试结束时如果直接停工具，用户会以为程序被关了/丢了。
- **期望**：停止前自动把被接管的窗口归位到主屏；或在 `stop` 返回里提示"以下窗口仍在虚拟屏上"。

---

## 4. 改进建议汇总（按优先级排序）

| 优先级 | 建议 | 解决的 Issue | 价值 / 影响 |
|---|---|---|---|
| P0 | 增加 `read_clipboard` / `write_clipboard` / `wait_for_clipboard_change` | VS-002 | 让"只能复制的值"可以直接读取，不用外部脚本反复点 |
| P0 | 为属性网格类控件提供读取通道（`read_table` 兜底或 `dump_element_properties`） | VS-001 | 把"30 次点击"变成"1 次读取"，显著减少操作次数 |
| P1 | 新增 `ensure_on_display`，或 `E_TARGET_OFFSCREEN` 自动纠正 | VS-003 | 让工具在 IDE 类应用上可用，无需外部搬窗口 |
| P1 | `get_ui_tree` 支持 `time_budget`/分页，截断显式告警 | VS-004 | 批量读取不丢数据，减少重复操作 |
| P1 | 快照强制失效（`invalidate_subtree`/`refresh_element`） | VS-005 | 避免读到错对象后的大面积返工 |
| P1 | daemon 自愈 + 客户端快速失败 | VS-006 | 长任务不中断，用户无需重启应用 |
| P1 | 客户端断开即释放应用所有权；`attach_only` 模式 | VS-007 | 会话切换不影响用户正在用的应用 |
| P2 | 修正 `wait_ms` 错误信息 | VS-008 | 减少误判和无效重试 |
| P2 | 默认 root 解析到已接管主窗口 | VS-009 | 减少无效调用 |
| P2 | `click_ref` 失败自动回退 bounds 点击 | VS-010 | 保持"引用定位"优势，减少坐标点击 |
| P2 | 新增 `wait_for_window_ready` / `wait_for_document` | VS-011 | 去掉盲等，提升效率 |
| P2 | OCR 增加置信度/语言/DPI 选项，并标注适用边界 | VS-012 | 让"读屏"可用于核对，而不是只用于定位 |
| P2 | 新增 `dump_element_properties`（含 toggle/enabled） | VS-013 | 一次拿全状态，减少往返 |
| P2 | `run_actions` 支持"读取步骤"并返回结果 | VS-014 | 批量任务可在一次调用内完成 |
| P2 | 统一坐标说明，点击回报"命中是否与预期一致" | VS-015 | 减少点偏导致的错误数据 |
| P2 | `press_keys` 支持数组/序列/`hold_ms` | VS-016 | 表达长按等真实操作语义 |
| P2 | `close_on_release` 默认 false | VS-017 | 调试对象不会被意外关闭 |
| P2 | 停止前把窗口归位主屏并提示 | VS-018 | 用户不会"找不到窗口" |

---

## 5. 附录

### A. 错误码原文汇总（本次实际遇到）

| 错误码 | 触发场景 | 关键原文 |
|---|---|---|
| `E_APP_START` | 把 `.ccwsln` 当可执行文件启动 | `Win32 193: The specified executable is not a valid application for this OS platform.` |
| `E_INVALID_ARG` | `wait_ms:90000` 超上限 | `参数 wait_ms 需要 <=（收到 Number）`；`expected_value:"60000"` |
| `E_INVALID_ARG` | 传未知参数 `max_until` | `未知参数 max_until` + `allowed:[…]` |
| `E_INVALID_ARG` | `press_keys {keys:["Enter"]}` | `参数 keys 需要 string（收到 Array）` |
| `E_NO_TARGET` | 客户端断开后继续操作 | `没有已接管的应用窗口，请先 launch_or_place_app` |
| `E_APP_OWNED` | 新客户端接管已占用窗口 | `窗口属于另一个客户端（client=c3）` |
| `E_ELEMENT_NOT_FOUND` | 树节点名不完全匹配/默认 root | `未找到匹配控件` |
| `E_ELEMENT_DISABLED` | 点"文档生成器"（禁用项） | `控件已禁用，拒绝触发` |
| `E_PATTERN_UNSUPPORTED` | 读属性网格行 | `该控件不支持 TextPattern/ValuePattern，无法读取文本` |
| `E_ELEMENT_NOT_FOUND`（read_table） | 读属性窗口 | `表格没有可读行（provider 未暴露 Grid/Table/DataItem…）` |
| `E_TARGET_OFFSCREEN` | 窗口被应用搬回主屏 | `find_element 的目标窗口已不在虚拟屏内…` |

### B. 关键数值对比

| 项 | 数值 | 用途 |
|---|---|---|
| 虚拟屏 | 1920×1080 @ (2560,0)，DPI 96 | 与主屏 2560×1600 分离 |
| 属性行数/对象 | 25 / 33~34 / 38~39 三档 | 说明属性面板高度与行数关系 |
| 单次 `find_element` 往返 | 约 0.3~2 s | 效率评估依据 |
| 审查规模 | 181 对象 / 48 状态表 / 5 标签页 | 任务量 |
| 状态表整表复制 | 3~27 行 × 20 列 | 证明 Ctrl+A/C 路径有效 |
| 报警表 | 17 行 × 16 列，值 1~11、13~18 | 证明标准表格可读 |
| 标签计数 | 外部 166 / 内存 36 | 页面核对结果 |
| 工程文件 | `PV800_App1.cha` 35258 字节，18:58:58 未变 | 只读证明 |

### C. 工具清单（25 个，`tools/list` 原文顺序）

```
assert_region, capture_screen, click, click_ref, click_text, close_tab,
find_element, gesture, get_element_text, get_environment, get_log,
get_processes, get_ui_tree, invoke_element, launch_or_place_app,
lease_input, list_windows, match_visual, press_keys, read_screen_text,
read_table, release_environment, run_actions, run_script, select_tab,
set_display, set_element_value, snapshot, type_text, wait_for
```

### D. 复现环境说明

- 应用：Rockwell CCW 23.00，工程为 PanelView 800（HMI）项目；
- 虚拟屏由 VSP daemon 创建（`\\\\.\\DISPLAY9`），窗口在虚拟屏内最大化；
- 所有"证据"均来自当次真实返回，未做美化或推测；
- 涉及颜色的数值为 CCW 的 BGR 整数（例如 `8404992 = #004080`），与本文 Issue 无关，仅用于说明"值确实读到了/没读到"。

---

> **给开发者的优先级建议**：先做 P0 两项（剪贴板、属性网格读取），它们决定这个工具在经典桌面软件上能否被称为"**通用**调试工具"；P1 决定长任务能否无人值守跑完；P2 决定长期使用的手感。
