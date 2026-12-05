# 手动验证脚本

用于硬件/DPI/VDD/属性网格的**手动**集成验证，不进入 CI。脚本会启动真实
daemon、移动鼠标，DPI 脚本还会临时修改显示缩放。

## 前置

```powershell
dotnet build VScreenPilot.slnx -c Debug
dotnet publish tools/TestTool/targets/UiTarget/UiTarget.csproj -c Release -r win-x64 `
  --self-contained true -o artifacts/uitarget
```

默认路径：

- daemon：`src/VScreenPilot.Server/bin/Debug/net10.0-windows10.0.19041.0/win-x64/VScreenPilot.exe`
- 靶标：`artifacts/uitarget/UiTarget.exe`

可用环境变量覆盖：

```powershell
$env:VSP_EXE  = "D:\path\to\VScreenPilot.exe"
$env:UITARGET = "D:\path\to\UiTarget.exe"
```

## 脚本

| 脚本 | 内容 | 预期 |
| --- | --- | --- |
| `cross_view_read.py` | 500 行 `reveal-grid`：`auto40`/`auto120`/`row_start=120/480`/`reveal=never` | 40/40、20/20、20/20；`auto120` 允许遮挡行 partial；500 行标签 |
| `dpi_matrix.py` | 100/125/150/175/200%：UIA bounds 中心输入点击 | 每档命中 `Submit`、`verified=true`，结束后恢复原缩放 |
| `vdd_cycles.py` | 同 daemon VDD 连续挂载/卸载 + UiTarget | 通常 6 次通过；43 后停止并提示恢复 |
| `notepad_place.py` | 175% + VDD 下 Notepad 放置 | 默认验证 `place=false` + `ensure_on_display`；`--try-place-true` 为高风险 opt-in |

### 跨视口属性值

```powershell
python tools/TestTool/verification/cross_view_read.py --dpi 0
```

`--dpi 0` 临时切到 100%（脚本结束恢复到 `--restore-dpi`，默认 3=175%）；不传则使用当前缩放，175% 下
可视行更少，`auto120` 可能更慢或 partial。

参考结果（100% DPI，确定性靶标）：

```text
auto40   40/40 值正确
auto120  102/120（遮挡行 partial）
page120  20/20
page480  20/20
never500 500 行标签
```

### DPI 矩阵

```powershell
python tools/TestTool/verification/dpi_matrix.py --original 3
```

`--original` 是恢复值：0=100%，1=125%，2=150%，3=175%，4=200%。
脚本使用 `SPI_SETLOGICALDPIOVERRIDE` 临时改缩放，并在 `finally` 恢复。
默认恢复 175%（索引 3）；如果你的桌面不是 175%，请显式传 `--original`。

### VDD 循环

```powershell
python tools/TestTool/verification/vdd_cycles.py --cycles 6
```

本机 Parsec VDD（WUDF）通常在 6 次后出现 `error=1291` → 43；这是驱动/环境
边界。出现 43 后以管理员运行：

```powershell
VScreenPilot.exe --recover-display
```

脚本本身不提权，只记录状态。它不会自动恢复，避免误改系统。

### Notepad 混合 DPI

```powershell
# 安全路径
python tools/TestTool/verification/notepad_place.py

# 高风险：175% + VDD 下 place=true 曾触发 VDD 43
python tools/TestTool/verification/notepad_place.py --try-place-true
```

安全路径预期：`place=false` 启动后 `ensure_on_display(mode=move)` 返回
`on_display=true`、`moved=true`，PnP `OK`。

## 安全

- 不要在有人使用该桌面时运行；输入点击会移动真实鼠标/前台窗口。
- DPI 矩阵会临时改变缩放，必须确认恢复值正确。
- VDD 循环和 `--try-place-true` 可能触发 43；先保存工作，准备好
  `--recover-display`（管理员）。
- 这些脚本不替代单元/契约测试；CI 仍以 `dotnet test` 为准。

## 参考

- [`docs/VScreenPilot-使用反馈复核-2026-12-05.md`](../../../docs/VScreenPilot-使用反馈复核-2026-12-05.md) §5.2
- [`技术文档.md`](../../../技术文档.md) §6.34、§15.3
- [`docs/CCW修复验证记录-2026-12-05.md`](../../../docs/CCW修复验证记录-2026-12-05.md) §13.5
