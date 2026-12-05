# PSAutocomplete

[![Windows CI](https://github.com/Notch-FGJ/PSAutocomplete/actions/workflows/windows.yml/badge.svg)](https://github.com/Notch-FGJ/PSAutocomplete/actions/workflows/windows.yml)
[![Release](https://img.shields.io/github/v/release/Notch-FGJ/PSAutocomplete)](https://github.com/Notch-FGJ/PSAutocomplete/releases/latest)
[![PowerShell 7.6+](https://img.shields.io/badge/PowerShell-7.6%2B-5391FE)](https://learn.microsoft.com/en-us/powershell/scripting/install/installing-powershell-on-windows)
[![Windows](https://img.shields.io/badge/OS-Windows-0078D4)](#快速开始)
[![MIT License](https://img.shields.io/github/license/Notch-FGJ/PSAutocomplete)](LICENSE)

运行在 Windows `pwsh` 进程内的实时多列补全与多行编辑模块。直接接管 `PSConsoleHostReadLine`，在提示符下方以类似 `zsh-autocomplete` 的多列网格实时展示候选，无需外层 PTY 代理。

![PSAutocomplete 演示：Git Spec 实时多列网格与 Esc 撤销、PowerShell 原生命令参数与语法高亮、Ctrl+R 历史筛选](docs/assets/completion-grid.gif)

- **输入即现多列网格**：内置声明式 CLI Spec 与内存历史快层瞬时响应，PowerShell 原生命令、参数、变量、对象成员和第三方补全器到达后稳定合并，不跳选。
- **不入侵你的终端环境**：不改写 prompt、控制台编码、`$PROFILE` 或已有补全器；`Disable-PSAutocomplete` 或 `Remove-Module` 随时精确恢复原有读行（如 PSReadLine）。
- **顺滑现代行编辑**：方向键实时预览、随时打字接管、确认与执行分离、内联幽灵历史建议（默认只读继承 PSReadLine 历史）、未闭合语法智能多行回车、`Ctrl+R` 历史模糊筛选、完整 Unicode 字素操作、选区剪贴板与撤销/重做。
- **开箱可定制**：布局模式、Catppuccin / TokyoNight 配色、装饰符号、快捷键、自定义 JSON Spec 以及 36 个常用外部 CLI 按需补全均可按会话配置。

## 为什么选择 PSAutocomplete

| 方案 | 典型限制 |
| :--- | :--- |
| **PSReadLine `InlineView`** | 仅提供单条历史幽灵文本，无实时多列补全候选面板。 |
| **PSReadLine `ListView` + `CompletionPredictor`** | 仅单列完整命令行列表；受 20 ms 预测超时限制，默认不预测命令名，慢速外部补全易丢失。 |
| **`inshellisense` 等外层 PTY 代理** | 经外层壳转发按键并覆盖绘制，天生存在转发延迟，且脱离当前 PowerShell 会话状态。 |
| **`PSCompletions` 等 Tab 菜单模块** | 需按 `Tab` 触发的独立补全库，非输入即现，且与原生 `Register-ArgumentCompleter` 生态割裂。 |

---

## 快速开始

> **环境要求**：Windows + **PowerShell 7.6+**（运行时为 .NET 10+，支持 MSI / ZIP / Microsoft Store 安装）。

### 一键安装（推荐）

自动下载最新 [GitHub Release](https://github.com/Notch-FGJ/PSAutocomplete/releases/latest) 的预编译压缩包，校验 `.sha256` 后安装到当前用户的 `PSModulePath` 并在本会话立即启用：

```powershell
irm https://raw.githubusercontent.com/Notch-FGJ/PSAutocomplete/main/install.ps1 | iex
```

若希望先审查脚本，并自动写入 `$PROFILE` 让每次启动 `pwsh` 生效：

```powershell
irm https://raw.githubusercontent.com/Notch-FGJ/PSAutocomplete/main/install.ps1 -OutFile install.ps1
./install.ps1 -AddToProfile
```

### 随时停用与回退

```powershell
Disable-PSAutocomplete        # 精确恢复导入前的 PSConsoleHostReadLine（如 PSReadLine）
Enable-PSAutocomplete         # 重新启用，保留当前会话配置
Remove-Module PSAutocomplete  # 卸载时同样自动恢复
```

<details>
<summary>手动下载预编译 ZIP</summary>

1. 打开 [Latest Release](https://github.com/Notch-FGJ/PSAutocomplete/releases/latest)，在 Assets 中下载 `PSAutocomplete-<version>-win.zip`（不是 GitHub 自动生成的 Source code），可选比对同页 `.sha256`。
2. 解压并导入：

```powershell
Expand-Archive ./PSAutocomplete-*-win.zip -DestinationPath ./modules
Import-Module ./modules/PSAutocomplete/PSAutocomplete.psd1
```

若希望直接使用 `Import-Module PSAutocomplete`，可将解压出的 `PSAutocomplete` 目录放入 `$env:PSModulePath` 下的用户模块目录（如 `Documents\PowerShell\Modules\PSAutocomplete\<version>\`）。

</details>

<details>
<summary>从源码构建（需要 .NET 10 SDK）</summary>

```powershell
git clone https://github.com/Notch-FGJ/PSAutocomplete.git
cd PSAutocomplete
dotnet build ./src/PSAutocomplete/PSAutocomplete.csproj -c Release
Import-Module ./bin/Release/PSAutocomplete/PSAutocomplete.psd1
```

构建产物位于 `bin/Release/PSAutocomplete/`（包含运行所需的全部 5 个文件）。重新编译 DLL 后请新开 `pwsh` 窗口加载；想在无 `$PROFILE` 的隔离会话试玩，可直接运行 `.\Start-Poc.ps1`。

</details>

---

## 常用快捷键

| 按键 | 默认行为 |
| :--- | :--- |
| 键入字符 | 下方实时显示多列补全网格，行尾自动展示暗色内联幽灵历史建议；历史模式下实时过滤 |
| `↓` / `→` / `←` / `↑`；`PageUp` / `PageDown` | 网格中实时预览或翻页，直接打字/空格即接管；行尾无选中时 `→` / `End` 整行采纳、`Ctrl+Right` / `Alt+F` 逐词采纳幽灵建议 |
| `Tab` / `Enter` | 有选中项时默认只**确认填入**不执行（`TabBehavior` 可切 `Cycle`）；无选中项时 `Enter` 执行，未闭合引号/括号/管道符末尾自动换行 |
| `Shift+Tab` | 反向预览候选（未选中或在首项时回绕到末项） |
| `Esc` | 撤销预览并恢复原光标；无预览时依次取消选区 → 关闭面板/隐藏建议 → 清空当前行 |
| 空行 `↑` / `↓`；`Ctrl+R` | 空行直接行内回溯历史；`Ctrl+R`（或非空行 `↑`）打开历史筛选面板 |
| `Ctrl+J` / `Shift+Enter`；`Alt+Backspace`；`Ctrl+L`；`Ctrl+Z` / `Ctrl+Y` | 插入换行；按词退格；保留提示符清屏；撤销 / 重做 |

> 完整快捷键表与 Win32 / VT（Bracketed Paste）输入差异见 [docs/CONFIGURATION.md](docs/CONFIGURATION.md)。

---

## 常用配置速查

所有配置仅作用于当前会话，不会修改 `$PROFILE`，需要持久化时写入 `$PROFILE` 即可：

```powershell
# 查看当前配置
Get-PSAutocompleteOption

# 按需启用 36 个常用原生 CLI 补全（uv / rg / fd / docker / kubectl / gh / dotnet / winget 等）
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $true }

# 调整外观与交互：叠放历史与补全、切换主题、确认后自动补空格、Tab 轮换
Set-PSAutocompleteOption @{
    LayoutMode                = 'StackedSections'
    Theme                     = 'TokyoNight'
    ShowPanelHeaders          = $false
    AutoAppendSpace           = $true
    TabBehavior               = 'Cycle'
    EnterBehaviorWhenSelected = 'ExecuteHistoryOnly'
}

# 从文件加载或恢复默认值
Set-PSAutocompleteOption -Path ./examples/compact.psd1
Set-PSAutocompleteOption -Reset
```

---

## 已知限制

- **终端连续拖窗缩放重绘**：在 WezTerm / Windows Terminal 编辑同一条命令时连续缩窄放宽，当前行提示符偶发消失（按 `Ctrl+C` 或 `Enter` 进入新行可恢复）。
- **复合字素显示列宽**：编辑、删除与选区均按完整 Unicode 字素处理，但 ZWJ 家庭 emoji、国旗等复合字素的显示列宽仍可能因终端/字体不同存在偏差。
- **历史存储**：默认以只读方式继承 PSReadLine 历史（`ConsoleHost_history.txt`，经 `SkipCommands` 过滤，不改写原文件），新执行的命令写入独立的 `%LOCALAPPDATA%\PSAutocomplete\history.jsonl`；可通过 `InheritPSReadLineHistory = $false` 关闭继承。

---

## 文档与许可

- **快捷键与全量配置**：[docs/CONFIGURATION.md](docs/CONFIGURATION.md)（含全部选项表、键位映射、Win32/VT 说明与 [examples/compact.psd1](examples/compact.psd1)）
- **两阶段补全、自定义 CLI Spec 与 36 个原生适配器**：[docs/COMPLETION.md](docs/COMPLETION.md)（含 JSON v1 契约与 [examples/teamctl.json](examples/teamctl.json)）
- **开发、架构、测试与发布**：[docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)
- **版本变更记录**：[CHANGELOG.md](CHANGELOG.md)
- 本项目基于 [MIT License](LICENSE) 开源。
