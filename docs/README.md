# VScreenPilot 文档总索引

> 版本：已发布 `0.4.0`；当前 main 为 `0.5.0` 开发线（未发版；41 个工具）
> 原则：**[`../技术文档.md`](../技术文档.md) 是唯一 as-built 事实源**。已完成的方案、历史审计与原始问题报告不再单独维护。

---

## 1. 当前事实源

| 文档 | 内容 | 何时看 |
| --- | --- | --- |
| [`../技术文档.md`](../技术文档.md) | as-built 主手册：架构、协议、41 个工具、显示/输入/感知、测试、验收、历史与限制 | 查机制、契约、默认值和已知限制 |
| [`../README.md`](../README.md) | 安装、接入、快速上手 | 第一次使用 |
| [`../README.en.md`](../README.en.md) | 英文简介 | 英文读者 |
| [`../CHANGELOG.md`](../CHANGELOG.md) | 版本变更与行为变化 | 升级前 |
| [`../需求文件.md`](../需求文件.md) | 需求与对外接口契约 | 确认“应该做什么” |
| [`errors.md`](errors.md) | 错误码、原因与修复建议 | 排错 |
| [`发布手册.md`](发布手册.md) | 版本号、构建、打包、winget 发布 | 发版 |
| [`mcp-config.example.jsonc`](mcp-config.example.jsonc) | OpenCode MCP 配置示例 | 接入 |
| [`VScreenPilot-使用反馈与Issue清单-2026-12-01.md`](VScreenPilot-使用反馈与Issue清单-2026-12-01.md) | 原始使用反馈、VS-001～VS-018 与证据 | 追溯问题来源 |
| [`VScreenPilot-使用反馈复核-2026-12-05.md`](VScreenPilot-使用反馈复核-2026-12-05.md) | VS-001～VS-018 的 2026-12-05 实机复核结果与评分修订 | 判断哪些问题已修复 |
| [`CCW安装实测与VSP问题记录-2026-12-05.md`](CCW安装实测与VSP问题记录-2026-12-05.md) | 2026-12-05 CCW 安装实测时间线与问题证据 | 追溯本次实测 |
| [`基于CCW安装实测的修复方案-2026-12-05.md`](基于CCW安装实测的修复方案-2026-12-05.md) | 本次实测暴露的 VSP 错误/功能缺陷与 P0/P1/P2 修复方案 | 制定修复计划 |
| [`CCW修复验证记录-2026-12-05.md`](CCW修复验证记录-2026-12-05.md) | 实施后的构建、测试与实机验证结果 | 复核交付 |
| [`../CONTRIBUTING.md`](../CONTRIBUTING.md) / [`../SECURITY.md`](../SECURITY.md) / [`../THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md) | 贡献、安全与第三方声明 | 工程与合规 |

## 2. 维护约定

1. **单一事实源**：工具名、参数、默认值、错误码以 `技术文档.md`、`docs/errors.md` 和 `tools/audit/baseline/0.5.0/server.json` 为准。
2. **变更留痕**：行为变化先写 `CHANGELOG.md`；不再新建“变更摘要”类平行文档。
3. **历史不再单独成文**：已完成任务的方案、实测报告和原始 issue 先提炼结论到 `技术文档.md` §17，再删除；需要原文时查 git 历史。
4. **数字同步**：工具数、错误码、环境变量由 `scripts/check-doc-facts.ps1` 校验；测试数、版本号等文档数字在 `README.md`、`README.en.md`、`技术文档.md`、`需求文件.md` 之间手工保持一致。
5. **提交前检查**：

```powershell
dotnet build VScreenPilot.slnx -c Release
dotnet test tests\VScreenPilot.Tests.Unit\VScreenPilot.Tests.Unit.csproj -c Release
dotnet test tests\VScreenPilot.Tests.Contract\VScreenPilot.Tests.Contract.csproj -c Release
node scripts\check-docs-links.mjs
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check-doc-facts.ps1
```

## 3. 已退役文档

| 原文档 | 去向 |
| --- | --- |
| `2026-11变更.md` | 内容并入 `CHANGELOG.md` 与 `技术文档.md`；删除 |
| `VSP工具缺陷和改进意见.md` | 问题清单并入 `docs/audit/2026-11-issues.md`；A5/E3 遗留记入 `技术文档.md` §17.2；删除 |
| `测试执行报告.md` | 移入 `docs/audit/2026-11-CCW实测报告.md`，后提炼进 `技术文档.md` §14.4、§17.6；删除 |
| `2026-11-修复方案.md` | 移入 `docs/audit/2026-11-issues-修复方案.md`，后提炼进 `技术文档.md` §17.4；删除 |
| `issues.md`（仓库根） | 移入 `docs/audit/2026-11-issues.md`，后提炼进 `技术文档.md` §17.4；删除 |
| `改造方案_2026-12-04.md` | VS-001～VS-018 映射并入 `技术文档.md` §17.5；删除 |
| `进一步修复方案_2026-12-05.md` | 工具契约与状态机并入 `技术文档.md` §6、§8、§9；删除 |
| `docs/2026-11-剩余任务与Issue复核.md` | R-01～R-06 与 S1～S14 并入 `技术文档.md` §15.7；L-01～L-08 已在 §13.6；删除 |
| `docs/架构说明.md` | 程序集、命名空间、IVT、测试闸门并入 `技术文档.md` §2、§3、§15；删除 |
| `docs/架构规则.md` | 阈值表与评审判断并入 `技术文档.md` §15.2；删除 |
| `docs/audit/2026-11-issues.md` | 结论并入 `技术文档.md` §17.4、§17.6；删除 |
| `docs/audit/2026-11-issues-修复方案.md` | 结论并入 `技术文档.md` §17.4；删除 |
| `docs/audit/2026-11-重构史.md` | 结论并入 `技术文档.md` §17.1、§17.6；删除 |
| `docs/audit/2026-11-CCW实测报告.md` | 性能与结论并入 `技术文档.md` §14.4、§17.6；删除 |
| `docs/audit/第一轮测试报告.md` | 结论并入 `技术文档.md` §17.6；删除 |
| `docs/audit/第二轮测试报告.md` | 结论并入 `技术文档.md` §17.6；删除 |
