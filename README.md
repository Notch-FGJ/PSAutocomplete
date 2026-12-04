# PSAutocomplete

运行在 Windows `pwsh` 进程内的实时补全与多行编辑模块。直接接管 `PSConsoleHostReadLine`，在提示符下方以类似 `zsh-autocomplete` 的多列网格实时展示候选，无需外层 PTY 代理。

- **进程内原生融合**：复用当前 PowerShell Runspace 的 `CommandCompletion.CompleteInput`、变量、对象成员和已有 `Register-ArgumentCompleter`，不改写 prompt、控制台编码、profile 或第三方补全器。
- **两阶段实时补全**：静态 CLI Spec 与会话内存历史先出候选并立即可选，原生补全到达后按实际编辑结果稳定合并，不跳选、不抢历史焦点。
- **顺滑编辑与多行体验**：方向键实时预览、随时打字接管编辑、确认与执行分离、`Shift+Tab` 反向预览、完整 Unicode 字素编辑、多行编辑、选区剪贴板与撤销/重做。
- **全面可配置与可逆接管**：布局、主题配色、装饰符号、快捷键、补全源与历史策略均可按会话配置；`Disable-PSAutocomplete` 或 `Remove-Module` 精确恢复原有读行函数（如 PSReadLine）。

---

![终端网格演示：输入 git 后筛选 status / stash，方向键预览，Esc 恢复，Tab 确认参数](docs/assets/completion-grid.gif)

实录：`git st` → `↓` / `→` 预览 → `Esc` 恢复，再用 `Tab` 确认 `--short`，无需执行命令。

## 为什么需要 PSAutocomplete

在 Windows / PowerShell 7 下，现有方案各有结构性取舍：

| 方案 | 典型限制 |
| :--- | :--- |
| **PSReadLine `InlineView`** | 仅提供单条历史幽灵文本，无实时多列补全候选面板。 |
| **PSReadLine `ListView` + `CompletionPredictor`** | 仅单列完整命令行列表；受 `ICommandPredictor` 20 ms 超时限制，官方插件禁用命令名预测，慢速外部补全易丢失。 |
| **`inshellisense` 等外层 PTY 代理** | 经外层壳转发按键并覆盖绘制，天生存在转发延迟，且游离于当前 PowerShell AST 与 Runspace 之外。 |
| **`PSCompletions` 等 Tab 菜单模块** | 需按 `Tab` 触发的独立补全库，非输入即现，且与原生 `Register-ArgumentCompleter` 生态割裂。 |

---

## 环境要求

- **操作系统**：Windows
- **PowerShell**：**PowerShell 7.6+**（运行时为 **.NET 10** 或更高版本；支持 MSI / ZIP / Microsoft Store 安装）
- **从源码构建**：.NET 10 SDK（如 `10.0.x`）

> [PowerShell 生命周期对照表](https://learn.microsoft.com/en-us/powershell/scripting/install/powershell-support-lifecycle#powershell-end-of-support-dates)中，PowerShell 7.4 / 7.5 / 7.6 分别运行在 .NET 8 / 9 / 10 上；本模块当前基线面向 PowerShell 7.6+ / .NET 10+。

---

## 安装与快速开始

### 1. 获取模块

**预编译模块**：在 [0.1.0 Release](https://github.com/Notch-FGJ/PSAutocomplete/releases/tag/0.1.0) 的 Assets 中下载 `PSAutocomplete-0.1.0-win.zip`（不是 GitHub 自动生成的 Source code）。可将 `Get-FileHash ./PSAutocomplete-0.1.0-win.zip` 的 SHA-256 与同页 `.sha256` 比对。解压并导入：

```powershell
Expand-Archive ./PSAutocomplete-0.1.0-win.zip -DestinationPath ./modules
Import-Module ./modules/PSAutocomplete/PSAutocomplete.psd1
```

**从源码构建**：

  ```powershell
  git clone --branch 0.1.0 https://github.com/Notch-FGJ/PSAutocomplete.git
  cd PSAutocomplete
  dotnet build ./src/PSAutocomplete/PSAutocomplete.csproj -c Release
  ```
  构建产物位于 `bin/Release/PSAutocomplete/`，请整体移动该目录（含 `.psd1`、`.psm1`、`.dll`、`NativeAdapters.json` 和 `NativeAdapterWorker.ps1`）。

### 2. 导入与启停

```powershell
# 从本地路径导入（或已放入 PSModulePath 时直接 Import-Module PSAutocomplete）
Import-Module ./bin/Release/PSAutocomplete/PSAutocomplete.psd1   # 导入即启用

# 查看 / 修改配置（仅作用于当前会话，不写 profile）
Get-PSAutocompleteOption
Set-PSAutocompleteOption -Path ./examples/compact.psd1         # 也支持 .json
Set-PSAutocompleteOption @{ LayoutMode = 'StackedSections'; ShowPanelHeaders = $false }
Set-PSAutocompleteOption -Reset                                # 恢复当前会话默认值

# 随时回退与恢复
Disable-PSAutocomplete                                         # 恢复导入前的 PSConsoleHostReadLine
Enable-PSAutocomplete                                          # 重新启用，保留当前会话配置
Remove-Module PSAutocomplete                                   # 卸载时也会自动恢复
```

若希望每次启动 PowerShell 自动启用，可在 `$PROFILE` 中按需加入：

```powershell
Import-Module PSAutocomplete
# 可选：加载个人配置或启用常用 CLI 按需补全
# Set-PSAutocompleteOption -Path "$HOME\.config\psautocomplete.psd1"
# Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $true }
```

> - 原本使用 PSReadLine 或自定义读行函数时，`Disable-PSAutocomplete` / `Remove-Module` 会精确恢复原函数绑定；原本无函数则恢复为空；若后续被其他模块接管，卸载不会覆盖对方。
> - 配置改动从下一次读行生效；`AutoLoadNativeCompleters` 与 `NativeCompletion` 对原生兜底的启停立即生效。
> - 重新编译引擎 DLL 后请新开 `pwsh` 会话加载（`Import-Module -Force` 不会热替换同一进程内已加载的不同 CLR 程序集）。
> - 想在无 profile 的独立会话中试用，可在仓库根目录运行 `.\Start-Poc.ps1`；默认仍使用模块历史文件（详见 [开发文档](docs/DEVELOPMENT.md)）。

---

## 默认交互与快捷键

所有默认键位均可通过 `KeyMap` 覆盖。

| 操作 | 默认行为 |
| :--- | :--- |
| 键入字符 | 下方实时显示多列补全网格；历史模式下实时重筛（删到空行自动收起；保留非空字符时即使零命中也保持面板）。 |
| `↓` / `→` / `←` / `↑`（网格中） | 实时预览填入候选并记住选择前的原始查询与光标；在预览中直接打字、敲空格或退格即接管当前内容继续编辑。 |
| `Tab` / `Enter` | 有选中项时默认均只**确认填入**不执行（无候选选中时 `Tab` 选首项，单候选直接确认）；无选中项时 `Enter` 提交执行。可通过 `EnterBehaviorWhenSelected` 调整。 |
| `Shift+Tab`（VT：`CSI Z`） | 按显示顺序反向预览，不确认；未选中或在首项时回绕到末项。 |
| `Esc` | 退出历史或撤销预览并恢复原始光标；无预览时依次取消选区 → 关闭面板 → 清空当前行。 |
| 空行 `↑` / `↓` | 直接在行内逐条回溯项目历史，不弹面板；`Enter` 一次提交，直接编辑即接管；最旧处停住，越过最新一条回到空行。 |
| `Ctrl+R`；非空单行 `↑` | 打开历史筛选面板，保留查询与光标且不自动选首项（空行按 `Ctrl+R` 仍列出历史）；`↑`/`↓` 预览，左右键接管并退出历史。 |
| `Ctrl+J`（Win32 也可用 `Shift+Enter`） | 插入换行；逻辑续行显示 ` >> `（屏幕软折行不重复显示）。多行时 `↑`/`↓` 优先跨逻辑行移动。 |
| `←` / `→`、`Backspace` / `Delete` | 按完整 Unicode 字素移动和删除（例如 `👍🏽`、`🇨🇳`、`👨‍👩‍👧‍👦` 一次跨越/删除，不留孤立修饰符）。 |
| `Home` / `End`、`Ctrl+A` / `Ctrl+E` | 前两者到当前逻辑行首/尾；后两者（以及 `Ctrl+Home` / `Ctrl+End`）到整段缓冲区首/尾。 |
| `Ctrl+Left/Right`、`Ctrl+Backspace/Delete`、`Ctrl+W/U/K` | 按词移动、前后删词、删到行首 / 行尾。 |
| `Shift+方向` / `Shift+Home/End`、`Ctrl+C/X/V` | 扩展选区；有选区时 `Ctrl+C` 复制、`Ctrl+X` 剪切，无选区时 `Ctrl+C` 取消当前行；`Ctrl+V` 读取系统剪贴板一次性粘贴（不执行）。 |
| `Ctrl+Z` / `Ctrl+Y` | 撤销 / 重做（连续键入的非空白字符合并为一组，导航不进撤销栈，确认或粘贴为独立一次编辑）。 |
| 空行 `Ctrl+D` | 输入 `exit` 退出当前 `pwsh` 会话。 |

### Win32 与 VT 输入模式差异

| 模式 | 说明 |
| :--- | :--- |
| `Win32`（默认） | 保留真实虚拟键码与修饰键。默认忽略 `Alt+Enter` 和返回 CR 的 `Ctrl+Enter`（防止误提交），`Shift+Enter` / `Ctrl+J` / 返回 LF 的 `Ctrl+Enter` 换行；编辑器内 `Ctrl+V` 整段粘贴且可一次撤销。终端自身的粘贴经 ConPTY 会拆为连续键入。 |
| `VT` | 仅在读行期间启用 Bracketed Paste，支持终端快捷键安全粘贴整段多行文本（不按中间回车提交，可一次撤销，单次超过 4 Mi 个 UTF-16 码元整段丢弃）。推荐用 `Ctrl+J` 换行。常见 ConPTY 输入将 `Shift+Enter` 转为普通回车，可能提交草稿；仅当终端发出独立报告（如 `CSI 13;2u`）时它才换行。 |

---

## 配置参考

`Set-PSAutocompleteOption` 按顶层字段增量更新；数组、`KeyMap` 和 `Colors` 整体替换，单个字段设为 `$null` 即恢复该字段默认值。未知键、非法颜色/键位/正则或越界数值会**整次拒绝**，保留原配置不变。`Get-PSAutocompleteOption` 返回独立快照。配置示例见 [examples/compact.psd1](examples/compact.psd1)。

| 选项 | 默认值 | 可选值与作用 |
| :--- | :--- | :--- |
| `InputMode` | `Win32` | `Win32` 或 `VT`（支持终端括号粘贴）。 |
| `KeyMap` | `@{}` | 快捷键 → 动作映射，如 `@{'Ctrl+G'='History'; 'Ctrl+R'='Ignore'}`。支持 `Enter`/`Tab`/`Escape`/`Backspace`/`Delete`、方向键、`Home`/`End` 及带 `Ctrl`/`Alt` 的字母（可加 `Shift`）；完整动作名见 [KeyBindings.cs](src/PSAutocomplete/KeyBindings.cs)。自定义映射时隐藏默认键位提示。 |
| `EnterBehaviorWhenSelected` | `Confirm` | `Confirm`（同 `Tab`，只确认）、`ConfirmAndExecute`（确认并提交）、`ExecuteHistoryOnly`（仅对历史项直接执行）。 |
| `LiveInsertOnNavigate` | `$true` | 关闭后方向键只高亮候选，确认时才替换到命令行。 |
| `AutoAppendDirectorySeparator` | `$true` | 目录补全自动补 `\` 并继续展开下级；带引号目录会将 `\` 和光标放在闭引号内。 |
| `LayoutMode` | `SinglePaneSwitch` | `SinglePaneSwitch`（单区切换）或 `StackedSections`（上方简短历史 + 下方补全，焦点区已有的整行历史不在只读区重复展示）。 |
| `MaxRows` / `MaxColumns` / `MaxColumnWidth` | `8` / `6` / `36` | 正文行上限 `1..40`、列上限 `1..16`、单列内容宽 `8..120`（受终端尺寸约束）。混合网格按常规补全定列宽，过长历史标签自动左缩略共同前缀（`…` / ASCII `<`）。 |
| `ShowPanelHeaders` / `ShowHints` / `ShowTooltips` | `$true` / `$true` / `$true` | 分别控制整行面板标题（关闭不占空行）、标题内快捷键提示、底部选中项详情栏。 |
| `Theme` / `GlyphMode` / `Colors` | `CatppuccinMocha` / `Unicode` / `@{}` | 主题：`CatppuccinMocha`、`TokyoNight`、`Terminal16`；符号：`Unicode`、`Ascii`、`NerdFont`；`Colors` 可用 `#RRGGBB` 覆盖任意颜色角色（角色表见 [Palette.cs](src/PSAutocomplete/Palette.cs)）。不会更改终端主题。 |
| `SpecCompletion` / `HistoryCompletion` / `NativeCompletion` | 全 `$true` | 三个补全源总开关。`HistoryCompletion` 仅控制补全网格中的历史快候选，不影响 `Ctrl+R`、`↑` 回溯或落盘；关闭 `NativeCompletion` 同时关闭宿主路径与动态补全。 |
| `BuiltInSpecs` | `@('git','agy')` | 启用的内置 Spec 子集，可传 `@()`，不影响会话自定义的 Spec。 |
| `AutoLoadNativeCompleters` | `$false` | 在 `NativeCompletion` 开启时，按需为当前会话启用常用原生 CLI 补全适配器（见下节）。 |
| `HistoryMode` / `HistoryPath` | `File` / `%LOCALAPPDATA%\PSAutocomplete\history.jsonl` | `File`、`MemoryOnly`、`Disabled`。自定义 `HistoryPath` 必须为绝对 `.jsonl` 路径；切换模式或路径隔离历史，不将内存记录写回磁盘。 |
| `SkipCommands` / `MemoryOnlyCommands` | `@()` / `@()` | 不区分大小写的非回溯正则数组，对完整命令匹配。前者跳过记录与落盘，后者仅留本会话内存；跳过优先，匹配超时按跳过处理。默认未内置敏感命令规则。 |
| `MaxHistory` / `HistoryDuplicates` / `HistoryMatch` | `5000` / `Consecutive` / `PrefixAndSubstring` | 内存容量 `1..100000`（不截断磁盘文件）。去重：`Consecutive`、`All`、`None`（按完整原文区分大小写识别）。匹配（不区分大小写）：`PrefixAndSubstring`、`Prefix`、`Fuzzy`。 |

---

## 补全来源与扩展

### 两阶段补全

每次输入批次结束时：
1. **快层（输入线程，亚毫秒级）**：先查已启用的声明式 CLI Spec，再查最近 512 条会话内存历史（最多返回 6 条更长的前缀命中）。有命中即可直接预览和选择，不等待宿主。
2. **原生层（宿主线程，当前 Runspace）**：运行 `CommandCompletion.CompleteInput`（18 ms 合并窗口、Latest-Wins）。仅当版本、文本和光标完全一致时合并到快层之后，按实际文本/光标编辑去重，保留原生提供者有意附带的尾空格。与 [carapace](https://carapace-sh.github.io/carapace-bin/setup.html#powershell) 等带颜色的补全桥共用时，列表和详情自动剥离第三方 SGR 配色并保留原插入文本。

### 声明式 CLI Spec

内置精选的 [git](src/PSAutocomplete/Specs/git.json) 与 [agy](src/PSAutocomplete/Specs/agy.json) 定义，支持按会话动态注册自定义 JSON Spec（完整示例见 [examples/teamctl.json](examples/teamctl.json)）：

```powershell
Get-PSAutocompleteSpec
Set-PSAutocompleteOption @{ BuiltInSpecs = @('git') }
Register-PSAutocompleteSpec -Path ./examples/teamctl.json
# 也支持直接传入哈希表，重名加 -Force 覆盖当前会话定义
Register-PSAutocompleteSpec -Spec @{ version = 1; name = 'mycli'; options = @(@{ name = '--help' }) }
Unregister-PSAutocompleteSpec teamctl
```

**JSON v1 契约**：

| 字段 | 说明 |
| :--- | :--- |
| `version`、`name`、`description` | 根对象必须含 `"version": 1` 与命令名；`description` 可选，展示为底部详情。 |
| `subcommands`、`options` | 递归子命令与本节点选项数组；选项名区分大小写（如 `-C` 与 `-c`）。 |
| 选项 `choices` / `value` | 二选一。`choices` 为静态枚举数组（按 PowerShell 字面量安全引用）；`value` 可为 `text` / `path` / `native`；均省略表示开关；名称以 `=` 结尾表示附着值形式（如 `--config=`）。 |
| 节点 `argument` / `showPathsOnEmpty` | `argument` 可为 `path` 或 `native`。`showPathsOnEmpty`（默认 `true`，仅 `argument: "path"` 可设为 `false`）在未输入首个位置参数前先展示选项并隐藏无关文件项（如内置 `git status`）。 |

Spec 不接受脚本字段；复杂表达式、变量、重定向、`--%` 及动态补全自动交由原生引擎处理。

### 可选：按需加载原生 CLI 补全适配器

正式模块默认不接管 `-NativeFallback`。需要为当前会话按需补齐常用外部 CLI 时可显式开启：

```powershell
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $true }
Get-PSAutocompleteNativeAdapter | Format-Table Name, Kind, State, Generator
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $false }
```

清单 [module/NativeAdapters.json](module/NativeAdapters.json) 目前收录 36 个官方支持 PowerShell 补全或标准查询协议的 CLI：

| 类别 | 命令 |
| :--- | :--- |
| 开发、构建与包管理 | `uv`、`ruff`、`ty`、`pixi`、`air`、`dotnet`、`winget`、`rustup`、`deno`、`just`、`task`、`mise` |
| 容器与 Kubernetes | `docker`、`podman`、`kubectl`、`helm`、`minikube`、`kind`、`k3d`、`k9s`、`flux`、`argocd` |
| 托管、发布与站点 | `gh`、`glab`、`goreleaser`、`nfpm`、`hugo` |
| 终端、文件与配置 | `rg`、`fd`、`bat`、`starship`、`rclone`、`restic`、`chezmoi`、`yq`、`op` |

- **懒加载与作用域安全**：开启或列表时不扫描 `PATH`、不启动任何工具。仅在文件系统目录为清单中的裸命令或 `name.exe` 补参数时按调用者作用域解析，已有专属补全器、局部别名、函数优先；只执行解析出的同名 `.exe`。
- **隔离执行**：生成的补全脚本仅在独立的无 profile `pwsh` 子进程中加载并复用；Cobra / `dotnet` / `winget` / `just` 使用各自官方参数协议查询，不将编辑文本当作脚本执行。固定参数协议按字面值传递正则、模板等参数；对于不透明脚本，遇到这类特殊字符时只查询可识别的静态候选表，否则不提供候选。
- **所有权与状态诊断**：若会话中已有其他 `-NativeFallback` 所有者，开启会原子报错且不覆盖对方；状态可在 `Get-PSAutocompleteNativeAdapter` 中查看（`NotLoaded` / `Loaded` / `Missing` / `Failed` / `TimedOut` / `QueryFailed`）。宿主环境变量变化时自动重建缓存；升级工具后可通过关闭再开启 `AutoLoadNativeCompleters` 清空缓存。仅在信任 `PATH` 上已安装 CLI 时启用。

---

## 已知限制

- **终端连续缩放后的重绘（已知未完全解决）**：在 WezTerm 和 Windows Terminal 中编辑同一条命令时连续缩窄、放宽窗口后再继续输入，当前行的 PowerShell 提示符有时会消失（上一条输出和草稿仍保留）。若要放弃草稿，可按 `Ctrl+C` 回到新提示符。
- **复合字素显示列宽**：编辑、移动、删除和选区均按完整 Unicode 字素处理，且直接通过 Unicode 写入控制台（CP936 等旧代码页下无需修改 `chcp`）；但 ZWJ 家庭 emoji、国旗等复合字素的显示列宽仍可能与不同终端/字体的实际折行存在偏差。
- **独立历史文件**：默认保存于 `%LOCALAPPDATA%\PSAutocomplete\history.jsonl`（每条命令占一行 JSON 字符串，保留换行与空白），不读取、迁移或修改 PSReadLine 历史文件。
- **版本范围**：当前仅支持 Windows + PowerShell 7.6+（.NET 10+）。

---

## 开发、变更与许可

- 架构说明、源码结构、沙盒演示、自动化测试与发布检查见 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。
- 版本变更记录见 [CHANGELOG.md](CHANGELOG.md)。
- 本项目基于 [MIT License](LICENSE) 开源。
