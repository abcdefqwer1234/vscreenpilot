# VScreenPilot 文档总索引

> 当前：41 个工具，77 个错误码。
> 原则：**[`../技术文档.md`](../技术文档.md) 是唯一 as-built 事实源**；其他文档只做入口、契约或专项补充，不重复描述实现。

---

## 1. 当前事实源

| 文档 | 内容 | 何时看 |
| --- | --- | --- |
| [`../技术文档.md`](../技术文档.md) | as-built 主手册：架构、协议、41 个工具、显示/输入/感知、测试、验收与限制 | 查机制、契约、默认值和已知限制 |
| [`../README.md`](../README.md) | 安装、接入、快速上手 | 第一次使用 |
| [`../README.en.md`](../README.en.md) | 英文简介 | 英文读者 |
| [`../CHANGELOG.md`](../CHANGELOG.md) | 版本变更与行为变化（唯一允许记录变更的地方） | 查历史行为差异 |
| [`../需求文件.md`](../需求文件.md) | 产品目标、行为契约与验收 | 确认“为什么做、保证什么、怎么验收” |
| [`errors.md`](errors.md) | 错误码、原因与修复建议 | 排错 |
| [`故障模式与对策.md`](故障模式与对策.md) | 已知故障现象、根因与当前对策 | 解释设计取舍、排查同类故障 |
| [`发布手册.md`](发布手册.md) | 版本号、构建、打包与 GitHub Release 发布 | 发版 |
| [`mcp-config.example.jsonc`](mcp-config.example.jsonc) | OpenCode MCP 配置示例 | 接入 |
| [`../CONTRIBUTING.md`](../CONTRIBUTING.md) / [`../SECURITY.md`](../SECURITY.md) / [`../THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md) | 贡献、安全与第三方声明 | 工程与合规 |

## 2. 维护约定

1. **单一事实源**：工具名、参数、默认值以 `技术文档.md` 与 `tools/audit/baseline/0.6.0/server.json` 为准；错误码以 `docs/errors.md` 与 `ErrorCatalog` 为准。
2. **变更留痕**：行为变化只写 `CHANGELOG.md`，不新建“变更摘要”类平行文档。
3. **文档边界**：已完成任务的方案、实测报告和原始 issue 不进当前事实源；需要解释设计原因时写入 `技术文档.md` §17 或 `故障模式与对策.md`。
4. **数字同步**：工具数、错误码、环境变量由 `scripts/check-doc-facts.ps1` 校验；版本号在 `README.md`、`README.en.md`、`技术文档.md` 顶部手工同步，基线目录名在 `技术文档.md`、`docs/README.md`、`CONTRIBUTING.md`、`tools/audit/README.md` 中手工同步；测试数与性能目标按实际状态维护。
5. **提交前检查**：

```powershell
dotnet build VScreenPilot.slnx -c Release
dotnet test tests\VScreenPilot.Tests.Unit\VScreenPilot.Tests.Unit.csproj -c Release
dotnet test tests\VScreenPilot.Tests.Contract\VScreenPilot.Tests.Contract.csproj -c Release
node scripts\check-docs-links.mjs
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check-doc-facts.ps1
```
