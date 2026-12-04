# Changelog

本项目遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

## [0.1.0] - 2026-12-04

首个公开预览版本，面向 Windows 上的 PowerShell 7.6+（.NET 10+）。公开版本从 `0.1.0` 重新编号；此前的 `0.3.0` 是内部开发版本号。

### 核心功能
- **进程内读行与多列实时补全**：直接接管 `PSConsoleHostReadLine`，通过 Win32 `ReadConsoleInputW` / `WriteConsoleW` 与 VT 同步帧渲染实现低延迟多列平铺补全网格；停用或卸载模块时精确恢复原有读行函数（如 PSReadLine），不改写 prompt、编码或 profile。
- **两阶段补全与声明式 CLI Spec**：输入线程先查静态 Spec（内置 `git`、`agy`，支持会话注册自定义 JSON v1 Spec）与内存历史快层，宿主线程在当前 Runspace 串行执行 `CommandCompletion.CompleteInput` 并按实际编辑稳定合并，保护 `global:LASTEXITCODE`。
- **按需原生 CLI 补全适配器（默认关闭）**：通过 `AutoLoadNativeCompleters = $true` 按需加载 36 个常用外部 CLI 的官方补全协议，支持调用者作用域优先级、隔离 worker 进程、字面正则/模板参数以及超时与进程树回收。
- **现代行编辑与多行支持**：支持方向键实时预览与随时接管、确认/执行分离、`Shift+Tab`（`CSI Z`）反向预览、带引号目录闭引号内自动补 `\`、完整 Unicode 字素移动/删除/选区、多行编辑、系统剪贴板、有界撤销/重做，以及可选 VT Bracketed Paste 模式。
- **可配置布局、主题与独立历史**：支持 `SinglePaneSwitch` / `StackedSections`、`ShowPanelHeaders` / `ShowHints` / `ShowTooltips`、`CatppuccinMocha` / `TokyoNight` / `Terminal16` 及自定义 RGB 覆盖、`KeyMap` 覆盖，以及按原文区分大小写索引、支持声明式过滤规则的独立 JSONL 历史。

### 已知限制
- 在 WezTerm 和 Windows Terminal 中编辑同一条命令时连续缩窄、放宽窗口后再继续输入，当前行 PowerShell 提示符偶发消失（按 `Enter` 或 `Ctrl+C` 进入下一行可恢复）。
- 复合 Unicode 字素（如 ZWJ 家庭 emoji）已支持整字素编辑，但显示列宽与不同终端/字体的实际折行仍可能存在偏差。
- 仅支持 Windows + PowerShell 7.6+（.NET 10+）；历史默认独立存储，不自动读取或修改 PSReadLine 历史文件。
