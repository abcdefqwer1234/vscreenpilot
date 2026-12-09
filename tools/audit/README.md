# tools/audit

审计与度量脚本集合。大多数脚本需要已构建的 `artifacts/server/VScreenPilot.exe` 和 Parsec VDD；本地无 VDD 时只应运行静态检查与 `--selftest`。

## 目录

| 路径 | 用途 |
| --- | --- |
| `arch_metrics.py` | 代码度量与自测；`--selftest` 验证解析器，`--inventory` 输出当前值 |
| `arch_rules.json` / `arch_baseline.json` | 度量规则与基线 |
| `capture_baseline.py` / `compare_baseline.py` | 抓取/对比工具、CLI、错误码基线 |
| `check_slo.py` | nightly 性能与稳定性阈值判定 |
| `vsp_client.py` | 极简 MCP stdio 客户端，供审计脚本复用 |
| `bench_*.py` | 协议、GUI、性能、稳定性、并发、UIA 压测、热插拔、回归等专项审计 |
| `ppt/` | PowerPoint 场景专项脚本与 oracle |
| `baseline/` | 工具/CLI/错误码/协议基线快照；`0.6.0` 是当前测试使用的基线，旧版本目录只作回归对比 |
| `targets/ClickProbe/` | 点击/窗口/稳定性审计使用的 WinForms 目标程序 |
| `fixtures/` | `arch_metrics.py --selftest` 的 golden 源码，**不是死代码** |
| `results/` | 本地/自托管 runner 输出，已 gitignore |

> `ppt/` 套件需要预置 `artifacts/ppt/VScreenPilot-PPT-测评.pptx`（已 gitignore，不入库）；文件缺失时 nightly 的 PPT 步骤会整段跳过。

## 常用入口

```powershell
# 静态度量（无需 VDD）
python tools\audit\arch_metrics.py --selftest
python tools\audit\arch_metrics.py --inventory

# 协议与 GUI 审计（需要 VDD 与已发布的 exe）
python tools\audit\bench_protocol.py --exe artifacts\server\VScreenPilot.exe
python tools\audit\bench_gui.py --exe artifacts\server\VScreenPilot.exe --out tools\audit\results\gui

# 抓取新基线
python tools\audit\capture_baseline.py --exe artifacts\server\VScreenPilot.exe --out tools\audit\baseline\<version>
```

全量入口见 `run_all.ps1`；CI/nightly 的调用方式见 `.github/workflows/ci.yml` 与技术文档 §15.4。

## 与 tools/TestTool 的分工

- `tools/TestTool/`：MCP 客户端冒烟、共享实例、daemon 崩溃、GUI 流程回归。入口是 `smoke-v2.mjs`、`share-smoke.mjs`、`daemon-smoke.mjs`、`run-all.mjs`。
- `tools/audit/`：性能、稳定性、协议契约、UIA 压测、热插拔与 schema 基线。入口是 `bench_*.py`、`check_slo.py`、`run_all.ps1`。

两套 GUI 目标的分工：

| 目标 | 位置 | 使用方 |
| --- | --- | --- |
| `UiTarget` | `tools/TestTool/targets/UiTarget` | `tools/TestTool/run-all.mjs` 的流程回归 |
| `ClickProbe` | `tools/audit/targets/ClickProbe` | `bench_protocol/regressions/stability` 的点击与窗口审计 |

两者职责不同，不合并；新增 GUI 目标时在对应目录下添加并在 README 登记。
