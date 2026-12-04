# PSAutocomplete

运行在 Windows `pwsh` 进程内的实时补全与行编辑模块。直接接管 `PSConsoleHostReadLine`，在提示符下方显示类似 `zsh-autocomplete` 的多列候选，不需要外层 PTY 代理。

**当前实现：Phase 3（两阶段补全与声明式 CLI Spec）。** 默认先显示静态 `git` / `agy` 和内存历史候选，再补上当前 PowerShell 会话的原生结果。保留已验收的读行接管/恢复、键位、主题、布局和历史交互。模块不改 prompt、编码、profile 或已有的补全器；独立演示入口仍可用。

| 已验证环境 | 证据范围 |
| :--- | :--- |
| Windows / PowerShell 7.7.0 / WezTerm（原 PoC 交互记录） | 实时网格、方向键预览、原位编辑与历史切换。 |
| Windows / PowerShell 7.6.7 / .NET 10.0.13 | Release 构建、编辑状态机回放、原生命令名和 `uv`、`fd`、`rg`、`dotnet` 五组补全探针，以及成功/异常/取消后的退出码。 |
| 同机独立 Windows ConPTY（固定输入驱动） | Win32：中文与 emoji、跨提示符输入、取消、修饰键和多行编辑。VT：括号粘贴、撤销/重做、多行历史回放，提交后由另一个控制台读取者取走尾随输入。在同一次读行中从 120 列连续缩到 8 列，在草稿中间插字，再放宽；直接检查上一条输出、提示符、唯一的草稿、硬件光标与提交文本。真实输入法、系统剪贴板和终端显示手感由人工验收。 |

**已知问题（未解决）：终端缩放后的输入行重绘。** 在 WezTerm 和 Windows Terminal 的实际使用中，编辑同一条命令时连续缩窄、放宽窗口，再继续输入，当前行的 PowerShell 提示符（如 `PS E:\Projects\PSAutocomplete> `）有时会消失，即使上一条输出和草稿仍正常可见。另在 WezTerm 中观测到回宽后，窗口显示的光标列与 Win32 控制台报告值短暂不同；它与提示符消失的关系尚未确定。

---

## 1. 背景与定位

### 为什么需要这个项目

在 Windows / PowerShell 7 环境下，现有方案各自存在结构性短板：

| 方案 | 典型痛点 |
| :--- | :--- |
| **PSReadLine `InlineView`** | 仅显示单条历史幽灵文本，无法快速浏览和选择多条历史；无实时补全候选面板。 |
| **PSReadLine `ListView` + `CompletionPredictor`** | 仅支持单列完整命令行列表（非 `zsh-autocomplete` 式多列平铺）；受 `ICommandPredictor` 硬性 20ms 超时约束，官方插件禁用了首词（命令名）预测，慢速外部补全易超时丢失。 |
| **`inshellisense` 等 PTY 代理** | 在 ConPTY 外层套壳转发按键并覆盖绘制，天生慢半拍；且游离于 PowerShell 原生 AST 与 Runspace 之外，无法利用 PowerShell 变量、对象成员与原生参数补全。 |
| **`PSCompletions` 等 `Tab` 菜单模块** | 属于按 `Tab` 触发的静态/独立补全库，非输入即现的实时补全，且与 PowerShell 原生 `Register-ArgumentCompleter` 生态割裂。 |

### 项目目标与通用化原则

- **核心体验**：直接替换 PowerShell 官方的 `PSConsoleHostReadLine` 入口，在进程内读取输入并绘制，实现**边打字边平铺展示**、**方向键实时填入并随时可接管编辑**、**历史与补全顺滑切换**。
- **补全来源**：以 **PowerShell 原生补全引擎**（`CommandCompletion.CompleteInput` + `Register-ArgumentCompleter`）为默认底座，常用外部 CLI 通过**可扩展的声明式 Spec / 插件提供者**按需补齐与加速。
- **通用化与可配置性（正式版原则）**：PoC 中使用的 Catppuccin Mocha 配色、单区切换布局、特定键位仅为默认预设之一。正式版**不硬编码个人偏好**，所有交互键位、面板排版、主题配色、补全源开关与历史策略均应通过统一配置对外暴露。

---

## 2. 模块、启动与配置

### 输入线程与宿主线程

模块的 `EditorSession.ReadLine()` 让独立线程处理 Win32/VT 输入与绘制，宿主线程留在当前 Runspace 中执行原生补全，以便访问当前会话的变量和已注册的 completer。

```text
通常使用: Import-Module PSAutocomplete -> PSConsoleHostReadLine -> EditorSession -> Reader
独立演示: Start-Poc.ps1 -> pwsh -NoProfile -> Host.ps1 -> 同一模块 (+ 演示提示符，开启 CLI 按需加载)

输入 / 绘制线程                               宿主线程 (当前 Runspace)
ReadConsoleInputW -> 编辑 -> Spec/内存历史     等待请求，保留一个待处理槽位
当前版本快候选可选  -- 文本、光标、Revision -> CommandCompletion.CompleteInput / 可选路径提供者
菜单预览不变        <- 同版本原生结果按项合并 --
VT 绘制
```

[CompletionEngine](src/PSAutocomplete/CompletionEngine.cs) 的 **Latest-Wins 只覆盖尚未开始的请求**：宿主被唤醒后留出 18 ms 合并窗口，普通编辑不会抢占正在运行的补全器。[LineEditor](src/PSAutocomplete/LineEditor.cs) 在每次编辑时立即让旧结果失效，一批按键只发送最后一次请求。等待期间可以继续显示原网格，但不能选取过期候选。若当前版本还没有候选，按 ↓ / Tab / Shift+Tab 只记下结果到达后的选择方向，复用同一次请求。结束当前行时请求停止活动管道，再将 Runspace 交还给宿主。

### 目录结构

```text
PSAutocomplete/
├── Start-Poc.ps1                  # 检测变更 -> dotnet build -> 启动独立 pwsh (-NoProfile)
├── Host.ps1                       # 只在独立演示中设置 UTF-8、提示符和实验 CLI 补全
├── module/                        # 模块入口、NativeAdapters.json 适配清单、NativeAdapterWorker.ps1
├── examples/compact.psd1          # 可直接加载的会话配置
└── src/PSAutocomplete/
    ├── PSAutocomplete.csproj      # net10.0 类库，PowerShellStandard.Library 仅供编译期引用
    ├── Reader.cs                  # 双线程编排、读入批次、退出回收、RunCompletionProbes 诊断入口
    ├── EditorSession.cs           # 每个模块实例的配置快照和历史生命周期
    ├── KeyBindings.cs / Palette.cs # 由两种输入路径共用的按键映射和渲染配色
    ├── LineEditor.cs              # 输入线程和回放测试共用的按键、预览及补全版本状态机
    ├── FastCompletion.cs / SpecCompletion.cs  # 输入线程：内存候选、PowerShell AST 中的字面 CLI 参数
    ├── SpecRegistry.cs / Specs/   # 会话注册表与内置 git、agy JSON 定义
    ├── CompletionSnapshot.cs      # 逐项替换范围、按实际编辑去重和稳定合并
    ├── CompletionEngine.cs        # Latest-Wins 队列与宿主线程原生 / 路径补全
    ├── ConsoleInterop.cs          # Win32 ConsoleMode 接管 (含 Ctrl+C / VT 输出) + WaitForMultipleObjects / ReadConsoleInputW
    ├── TerminalRenderer.cs        # Catppuccin Mocha 着色、VT 同步输出绘制、底部滚屏锚点修正、Tooltip 底栏
    ├── CompletionGridView.cs      # 候选显示宽度、历史缩略标签和只读区过滤，不改候选原文
    ├── MenuState.cs               # 单区切换状态机 (Hidden / CompletionGrid / HistoryList)、网格行列与翻页滚动
    ├── SyntaxHighlighter.cs       # 基于无 Runspace 依赖的 Parser.ParseInput 提供实时语法高亮
    ├── LineBuffer.cs              # 多行文本、光标、选区和按词编辑
    ├── EditJournal.cs             # 有界撤销/重做，菜单导航不产生文本编辑记录
    ├── InputLayout.cs             # 文本偏移与物理行列映射、选区绘制
    ├── WindowsClipboard.cs        # 用户显式请求的 Unicode 文本复制/粘贴
    ├── VtInputDecoder.cs          # 可选 VT 键盘及括号粘贴分帧，共用同一编辑状态机
    ├── TextWidth.cs               # 按 Rune 计算列宽（含 CJK 双宽）、截断与对齐
    └── HistoryStore.cs            # 独立 JSONL 历史，一条命令（含多行）占一条记录
```

### 环境

模块要求 Windows、PowerShell 7.6+ 且运行时为 .NET 10 或更高版本。独立演示脚本启动 `pwsh.exe`；从源码构建需要支持 `net10.0` 的 SDK（如 .NET 10 SDK），加载 DLL 则取决于 **`pwsh` 自身的运行时**。[微软的版本对照表](https://learn.microsoft.com/en-us/powershell/scripting/install/powershell-support-lifecycle#powershell-end-of-support-dates)列出 PowerShell 7.4 / 7.5 / 7.6 分别使用 .NET 8 / 9 / 10，不能从编译期引用推断整个 7.x 都兼容。

### 在当前会话使用

在仓库根目录运行。构建产物位于 `bin/Release/PSAutocomplete/`，请整体移动该目录（含清单、脚本、适配表和引擎 DLL）；不需要安装到全局模块目录。

```powershell
dotnet build ./src/PSAutocomplete/PSAutocomplete.csproj -c Release
Import-Module ./bin/Release/PSAutocomplete/PSAutocomplete.psd1  # 导入即启用
Get-PSAutocompleteOption
Set-PSAutocompleteOption -Path ./examples/compact.psd1         # 也支持 JSON
Set-PSAutocompleteOption @{ InputMode = 'VT'; MaxColumns = 2 }
Set-PSAutocompleteOption -Reset                               # 恢复当前会话默认值
Disable-PSAutocomplete                                        # 恢复之前的读行函数
Enable-PSAutocomplete                                         # 重新启用，保留此实例的配置
Remove-Module PSAutocomplete                                  # 已启用时也会恢复
```

若父目录已位于 `$env:PSModulePath`，可直接 `Import-Module PSAutocomplete`。原来使用 PSReadLine 或自定义读行函数都会恢复；原来无函数则恢复为空。如果其他模块后来接管，停用不会覆盖它。设置仅作用于当前模块实例，不写 profile。编辑选项从下一次读行生效；原生兜底的启停立即生效。文件路径由调用者显式指定；用 PSD1 时只读取数据文件，不执行脚本。重编引擎后用新的 pwsh 会话加载；`Import-Module -Force` 不会热替换不同的 CLR 程序集。

### 配置契约

`Set-PSAutocompleteOption` 按顶层字段更新；数组、`KeyMap`、`Colors` 整体替换，单个字段设为 `$null` 即恢复该字段的默认值。未知键、非法配色/键位/正则或超范围数值会拒绝整次更新，保留上次配置。`Get-PSAutocompleteOption` 返回独立快照。下面是实际生效的选项，最短示例见 [compact.psd1](examples/compact.psd1)。

| 选项 | 可选值 / 作用 |
| :--- | :--- |
| InputMode | `Win32`（默认）或 `VT`（终端括号粘贴）。 |
| KeyMap | 快捷键 → 动作的覆盖，如 `@{'Ctrl+G'='History'; 'Ctrl+R'='Ignore'}`。不覆盖的按键保留默认行为；要移动而非增加别名，显式 Ignore 原键。支持 Enter/Tab/Escape/Backspace/Delete、方向键和 Home/End，或带 Ctrl/Alt 的字母，可加 Shift；VT 以终端实际能区分的键码为准。完整动作名见 [KeyBindings.cs](src/PSAutocomplete/KeyBindings.cs)。自定义映射时隐藏默认键位提示。 |
| EnterBehaviorWhenSelected | `Confirm`（默认只确认）、`ConfirmAndExecute`（确认并提交）、`ExecuteHistoryOnly`（只对历史项直接执行）。默认 Tab 对应的 `Complete` 动作始终不执行。 |
| LiveInsertOnNavigate / AutoAppendDirectorySeparator | 默认均开启；前者关闭时方向键只高亮，确认时才替换；后者控制目录补全的自动分隔符。开启时，带引号的目录会把分隔符和光标放在闭引号内，确认后可继续补子项；文件不加分隔符。 |
| LayoutMode | `SinglePaneSwitch`（默认）或 `StackedSections`。叠放时上方简短历史、下方补全；按 Ctrl+R 切换操作区。焦点区已有的整行历史不在只读区重复展示；只读区没有剩余候选时不占行，空间不足时优先保留焦点区。 |
| MaxRows / MaxColumns / MaxColumnWidth | 面板正文行上限 1–40（默认 8）、列上限 1–16（6）、单列内容宽 8–120（36），仍受窗口尺寸约束。混合网格按普通补全项定列宽；只有历史项时按历史定宽。过长的历史标签可省略共同前缀（左侧 `…`，ASCII 模式为 `<`），预览和确认始终使用完整原文。 |
| ShowPanelHeaders / ShowHints / ShowTooltips | 默认均为 `$true`。`Set-PSAutocompleteOption @{ ShowPanelHeaders = $false }` 隐藏 Completions 和 History 整行标题（含条目数、快捷键和横线），不占空行。仅关闭 `ShowHints` 则保留标题和数量；`ShowTooltips` 单独控制选中项详情。 |
| Theme / GlyphMode / Colors | `CatppuccinMocha`（默认）、`TokyoNight`、`Terminal16`；装饰符号 `Unicode`（默认）、`Ascii` 或 `NerdFont`。可用 `#RRGGBB` 覆盖角色，例如 `@{Colors=@{Command='#66BBFF'; SelectionBackground='#303040'}}`。完整角色见 [Palette.cs](src/PSAutocomplete/Palette.cs)。不会更改终端主题。 |
| SpecCompletion / HistoryCompletion / NativeCompletion | 三个补全源开关，默认全开。HistoryCompletion 仅控制普通补全网格的历史快候选，不改变 Ctrl+R、↑ 回溯或历史保存。关闭 NativeCompletion 同时关闭宿主路径 / 动态补全。 |
| AutoLoadNativeCompleters | 正式模块默认 `false`；设为 `true` 时，在 NativeCompletion 打开的情况下使用下方的会话级按需清单。独立演示默认开启。 |
| BuiltInSpecs | 默认 `@('git','agy')`；可传子集或 `@()`，不影响已注册的自定义 Spec。见第 3.3 节。 |
| HistoryMode / HistoryPath | `File`（默认）、`MemoryOnly`、`Disabled`。File 使用专用 JSONL；自定义路径必须为绝对 `.jsonl` 路径。模式/路径切换隔离历史，不把内存会话的条目抄回磁盘。 |
| SkipCommands / MemoryOnlyCommands | 不区分大小写的非回溯正则数组，对完整命令匹配。前者既不记忆也不落盘；后者仅入本会话内存。跳过优先，匹配超时跳过。默认均为空，未内置敏感命令识别。 |
| MaxHistory / HistoryDuplicates / HistoryMatch | 内存最多 1–100000 条（默认 5000，不截断磁盘文件）。`Consecutive`（默认）合并相邻重复，`↑` 和 `Ctrl+R` 每条只显示最近一次；`All` 将重复命令移到最新；`None` 保留每次执行。搜索不区分大小写：`PrefixAndSubstring`（默认）、`Prefix`、`Fuzzy`（前缀优先，再子串、再有序子序列，同级最新优先）。 |

历史去重按整条命令区分大小写：搜索 `GIT BR` 能同时找到 `git branch -d demo` 和 `git branch -D demo`，选择后保留原文。普通补全网格中，完全相同的历史编辑只提供一项，即使 `HistoryDuplicates = None`。

> 默认历史文件是 `%LOCALAPPDATA%\PSAutocomplete\history.jsonl`，不读取、迁移或修改 PSReadLine 日常历史。每条命令以一个 JSON 字符串保存，保留换行和空白。过滤和容量配置不重写或清理既有磁盘记录。

### 可选：按需加载官方 CLI 补全

正式模块默认只复用已有补全器。要为**当前会话**补上常用 CLI：

```powershell
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $true }
Get-PSAutocompleteNativeAdapter | Format-Table Name, Kind, State, Generator
# 首次在提示符输入 gh rep，已有 GitHub CLI 时应出现 repo；查看具体来源和状态：
Get-PSAutocompleteNativeAdapter | Where-Object Name -eq gh | Format-List
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $false }
```

[项目维护的清单](module/NativeAdapters.json)逐项给出生成参数和上游来源。它描述的是“如何向已安装版本索取补全”，不是另一套 CLI 参数表：

| 类别 | 命令 |
| :--- | :--- |
| 开发、构建与包管理 | `uv`、`ruff`、`ty`、`pixi`、`air`（Posit）、`dotnet`、`winget`、`rustup`、`deno`、`just`、`task`（Go Task）、`mise` |
| 容器与 Kubernetes | `docker`、`podman`、`kubectl`、`helm`、`minikube`、`kind`、`k3d`、`k9s`、`flux`、`argocd` |
| 托管、发布与站点 | `gh`、`glab`、`goreleaser`、`nfpm`、`hugo` |
| 终端、文件与配置 | `rg`、`fd`、`bat`、`starship`、`rclone`、`restic`、`chezmoi`、`yq`（Mike Farah）、`op`（1Password） |

- **何时加载**：开启或列清单均不扫描 PATH、不运行 CLI。只有在文件系统位置为清单中的裸命令或 `name.exe` 补参数时，才按宿主命令优先级解析。已有专属补全器始终优先，哪怕返回零项。只会运行解析出的同名 `.exe`。别名和函数按调用者作用域解析：即使只在当前脚本内将 `fd` 指向 `Write-Output`，也不会启动 `fd.exe` 的适配器；显式输入 `fd.exe` 仍可补可执行文件的参数。脚本包装器、显式路径、复杂表达式和未知 CLI 保持 PowerShell 原行为。
- **候选从哪里来**：例如 [gh](https://cli.github.com/manual/gh_completion) 生成参数为 `completion -s powershell`，[kubectl](https://kubernetes.io/docs/reference/kubectl/generated/kubectl_completion/) 为 `completion powershell`，[Ruff](https://docs.astral.sh/ruff/configuration/) 为 `generate-shell-completion powershell`。普通生成脚本只在私有 `pwsh -NoProfile` 子进程内按需加载并复用。Cobra 类先核对生成器，再用同一 CLI 的 `__complete` 参数协议索取动态值，不把编辑中的文本当作脚本执行。[dotnet](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-complete) 和 [WinGet](https://learn.microsoft.com/en-us/windows/package-manager/winget/tab-completion) 走官方 `complete` 查询，并传命令内的光标位置。
- **字面参数**：固定参数协议把正则、Docker 格式模板、`pkg@1.0` 等作为数据传递。生成脚本遇到含 shell 特殊字符的字面参数时，只从可识别的静态候选表读取选项，不将该行交给会重新解析命令的脚本。未知脚本格式在该上下文不提供候选；变量展开、参数展开（splat）、重定向和注释不由适配器处理。
- **所有权与恢复**：这是会话级 [`-NativeFallback`](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/register-argumentcompleter#-nativefallback)，不是为清单里的每个名字预注册。若该位置已有所有者，启用会报错，原配置不变；若后来被接管，停用或卸载不会覆盖对方。关闭 `NativeCompletion` 也会释放本模块的兜底和子进程。只应启用自己信任的 PATH 上的 CLI；动态查询使用该工具本身的权限与配置，例如 Kubernetes 工具可能访问当前集群。
- **诊断与重试**：初始 `NotLoaded`，成功后 `Loaded`；无可执行文件、生成器不兼容、超过 5 秒分别显示 `Missing`、`Failed`、`TimedOut`，不会每按一个键都重试。单次查询失败为 `QueryFailed`，可随下次输入重试。查询跟随当前工作目录；宿主环境变量（例如 `KUBECONFIG` 或 `PATH`）变更时，下一次匹配会重建缓存以使用新环境。安装/升级工具后可将开关关再开，清空缓存。生成期间提交或取消会回收活动子进程，后续仍可使用。静态 Spec 和历史快层不等生成器。

本机对 `uv`、`rg`、`fd`、`dotnet`、`gh`、`kubectl`、`docker`、`rustup`、`starship`、`winget` 实际断言了候选内容。清单其余条目按上游文档或源码收录，是否可用取决于安装版本。

### 独立演示与诊断

```powershell
.\Start-Poc.ps1           # 必要时构建，启动独立 pwsh；输入 exit 退出
.\Start-Poc.ps1 -Rebuild  # 强制重新编译并启动
.\Start-Poc.ps1 -VtInput  # 可选：让支持 Bracketed Paste 的终端安全发送整段文本
```

| 输入方式 | 换行与粘贴 |
| :--- | :--- |
| 默认 Win32 | 保留真实虚拟键码和修饰键。默认忽略 `Alt+Enter` 和返回 CR 的 `Ctrl+Enter`，不确认或提交；`Ctrl+Enter` 返回 LF 时与 `Ctrl+J` 一样换行。用 `Shift+Enter` 也可换行；发给编辑器的 `Ctrl+V` 从剪贴板一次性插入，不执行。 |
| `-VtInput` | 只在读行期间启用 Bracketed Paste。支持该协议的终端可用自己的粘贴快捷键，一整段（含换行）只产生一次编辑。稳定的换行键是 `Ctrl+J`（LF）。实测 Win32 按键报告经 ConPTY 转成 VT 时，`Ctrl+Enter` 也发 LF，`Shift+Enter` 发普通回车 CR（确认或提交）。若终端直接发送独立的 Shift+Enter 报告（如 CSI `13;2u`），仍会插入换行。 |

**终端粘贴与编辑器读取剪贴板是两条路径。** 默认 Win32 读法下 ConPTY 会去掉括号标记，终端粘贴像连续键入：例如粘入 `Write-Output two`，按一次 Ctrl+Z 只撤回 `two`，前面的命令和空格保留。终端粘贴多行还可能等同于逐行按 Enter。发给编辑器的 Ctrl+V 和 VT 括号粘贴都有整段边界，各可一次撤回。PoC 不用输入速度猜测粘贴。VT 路径不请求 Win32 键盘报告，以免把已入队的编码串留给接下来的控制台程序。

演示宿主 [Host.ps1](Host.ps1) 启用上面的同一个按需开关；不会在启动时预跑生成器。这些候选来自原生层，而不是内置 JSON Spec。以下探针输出原生匹配数和耗时，不含键盘或终端绘制。

```powershell
[PSAutocomplete.Reader]::RunCompletionProbes(@('Get-Ch', 'uv run --a', 'fd --ex', 'rg --co', 'dotnet bu'))
```

---

## 3. 正式版需求与可配置化设计

### 3.1 交互与键位模型（均应支持配置覆盖）

- **默认实时行为**：
  - 在普通编辑状态键入字符时，下方实时展示多列平铺补全网格；在历史状态则筛选历史；
  - 方向键移动选择候选项（补全或历史）时，**实时预览填入命令行**，同时保存进入选择前的原始输入基准；
  - **随时无缝接手编辑**：预览填入后，直接打字、敲空格、退格、删词或在历史模式下左右移动光标，直接保留当前已填入内容继续编辑；
  - **确认与执行分离**：有选中项时 `Tab` 与 `Enter` 均确认填入并继续编辑；无选中项时 `Enter` 提交执行；
  - **撤销预览**：`Esc` 恢复手动选择前的查询及光标；直接编辑后已接管当前行，Esc 退出历史只关闭面板，不撤销已输入的字符。
- **模块已接入的交互选项**：
  - `EnterBehaviorWhenSelected`: `Confirm`（默认，同 `Tab`）| `ConfirmAndExecute` | `ExecuteHistoryOnly`
  - `LiveInsertOnNavigate`: `true`（默认）| `false`
  - `AutoAppendDirectorySeparator`: `true`（默认，选中目录自动补 `\` 并展开下级）| `false`
  - 自定义 KeyMap（允许重绑导航、切换历史、确认、撤销、清行、选区等快捷键）。

### 3.2 面板排版与外观（可配置）

- **布局模式 (`LayoutMode`)**：
  - `SinglePaneSwitch`：默认平铺补全网格，`Ctrl+R` 切换到历史列表；普通单行非空时也可按 `↑`，空行的 `↑` 则直接回溯（当前 PoC 默认）；
  - `StackedSections`：上方紧凑历史 + 下方平铺补全网格同屏展示（更贴近经典 `zsh-autocomplete`）；
  - 可配置最大显示行数、单列最大宽度、最大列数、是否显示底部 Tooltip 说明栏与顶部快捷键提示栏。
- **主题与符号 (`Theme` / `GlyphMode`)**：
  - 内置多套主题（如 `Terminal16` 继承终端配色、`CatppuccinMocha`、`TokyoNight`、自定义 RGB 映射）；
  - 符号集支持 `Unicode` / `NerdFont` / `Ascii` 降级。

### 3.3 补全引擎与扩展机制

**同一输入，分两次更新。** 输入批次的最后一次编辑先查静态 Spec，再查本会话内存历史；有结果就能用方向键或 Tab 选择，不等宿主。历史只在行末查找以当前输入开头且更长的命令（忽略大小写），最多扫描最近 512 条、返回 6 条。快层只处理 1–4096 个 UTF-16 码元的非空白输入，不启动 CLI、不枚举磁盘。无快层命中时继续等原生结果。

宿主照常运行 `CommandCompletion.CompleteInput`。只有文本、光标和 revision 全部匹配才合并：保留快层顺序，追加会产生不同**文本或光标**的原生编辑。每项有自己的替换范围；整行历史与词级选项可以共存。原生到达不移动当前选中项，不抢历史焦点，不破坏 Esc 的恢复位置。原生提供者有意附带的尾空格也会保留。

#### 注册与选择 Spec

```powershell
Get-PSAutocompleteSpec                                  # Name / Source / Enabled
Set-PSAutocompleteOption @{ BuiltInSpecs = @('git') }    # 只启用 git 内置定义
Register-PSAutocompleteSpec -Path ./examples/teamctl.json
# 现在可以输入 teamctl build --profile r，不需要安装示例 CLI
Unregister-PSAutocompleteSpec teamctl
Set-PSAutocompleteOption -Reset
```

内置 [git](src/PSAutocomplete/Specs/git.json)、[agy](src/PSAutocomplete/Specs/agy.json) 是常用命令的精选子集，随 DLL 分发。注册也可用 `-Spec @{version=1; name='mycli'; options=@(@{name='--help'})}` 传入数据。重名默认报错；显式 `-Force` 替换当前会话的定义，注销后恢复原来的内置选择。配置 Reset 不会注销自定义 Spec；模块卸载释放注册表。

**JSON v1 格式**（完整示例见 [teamctl.json](examples/teamctl.json)）：

| 字段 | 契约 |
| :--- | :--- |
| `version`、`name`、`description` | 根对象必须有 `"version": 1` 和命令名；描述可选，显示为详情。字段名使用示例中的小驼峰拼写。 |
| `subcommands`、`options` | 每个命令节点可有子命令数组和本节点的选项数组；子命令递归使用相同节点格式（无 `version`）。选项名区分大小写，例如 Git 的 `-C` 与 `-c`。 |
| 选项的 `choices` / `value` | 二选一。`choices` 为字符串数组，静态值按 PowerShell 字面量引用。`value` 可为 `text`（消费一个普通参数）、`path`（宿主当前目录/PowerShell provider 的文件名）、`native`（动态值由已有的原生补全器提供）。均省略即开关；名字尾部的 `=` 表示附着值形式，如 `--config=`。 |
| 节点的 `showPathsOnEmpty` | 默认 `true`。`argument: "path"` 的节点可设为 `false`：尚未开始输入第一个位置参数时先展示选项。内置仅 `git status` 启用此偏好；输入 `sr`、`.\`、`-- ` 或已经给出路径后，仍正常补路径。`git add` 保留默认。 |
| 节点的 `argument` | 可为 `path` 或 `native`，指定位置参数来源。Spec 按光标所在的字面命令/参数解析；管道、分号、前置命令和行中替换保留其余文本。未知选项、变量表达式、重定向、`--%` 等复杂上下文交给原生引擎。 |

在 `choices` 枚举值位置（包括零匹配）或上述暂不列路径的空位，原生层只滤掉 PowerShell 标为 `ProviderItem` / `ProviderContainer` 的候选，不按文本猜测文件名。其他原生候选和独立历史来源照常；`cd E:` 仍按 PowerShell 的盘内当前位置补全。

Spec 不接受脚本字段。真正的动态提供者仍用 PowerShell 的 `Register-ArgumentCompleter -Native` 注册；模块不改写这些按名称注册的补全器。与 [carapace 的 PowerShell 注册方式](https://carapace-sh.github.io/carapace-bin/setup.html#powershell) 共用时，列表和详情忽略第三方 SGR 配色，使用模块主题，插入文本不裁剪。

### 3.4 编辑能力与历史管理

- **行编辑补齐**：
  - 完整词级与行级编辑：`Ctrl+Backspace`、`Ctrl+Delete`、`Ctrl+Left/Right`、`Ctrl+W/U/K`、`Ctrl+A/E`；
  - 撤销 / 重做栈 (`Ctrl+Z` / `Ctrl+Y`)；
  - 多行命令编辑（如 `Shift+Enter` 换行、多行历史回放与正确光标映射）；
  - 文本选区与剪贴板（`Shift+方向`、`Ctrl+C` 有选区复制/无选区取消、`Bracketed Paste` 正确处理多行粘贴）。
- **历史策略（可配置）**：
  - 保持独立历史为默认值；实现写入前过滤和 PSReadLine 格式的保真回读后，再开放共享读写选项；
  - 已提供声明式过滤、最大条数、去重与匹配策略（见第 2 节）。

### 3.5 模块封装与分发

- 构建生成标准清单、脚本入口和内嵌 Spec 的引擎 DLL。读行 / 配置命令见第 2 节，会话 Spec 命令见第 3.3 节。
- Gallery / GitHub Releases、安装分发和更广泛的终端矩阵交给 Phase 4。

---

## 4. 当前能力与阶段验收

### Phase 1B 的交互约定

| 操作 | 结果 |
| :--- | :--- |
| 普通空行 ↑ / ↓ | ↑ 直接在行内回溯项目历史，不显示面板；继续 ↑ 向旧、↓ 向新，最旧处停住，越过最新一条回到空行。即使取到多行命令，继续按键仍按整条回溯；Enter 一次提交，直接编辑则接管文本。 |
| Ctrl+R；或普通非空单行编辑时 ↑ 打开历史 | 保留查询与光标，只列结果，不选首项。显式在空行按 Ctrl+R 仍列出历史。编辑时实时重筛：删到空行自动收起；只要还有字符（含空格），即使零命中也保持面板。排序为最近优先的前缀匹配，再排子串匹配。 |
| 历史中 ↑ / ↓ | 手动选中后才把候选预览到行内。直接 Esc / Ctrl+R 退出并恢复选择前的查询；打字则接管画面中的预览，再用新文本筛历史。左右键接管并退出历史。多行命令在列表中用 ↵ 表示换行，选中时填入原命令。 |
| Tab / Enter | 有候选选中时只确认，不执行；没有选中项时 Enter 提交当前缓冲区。原网格的方向键预览、单候选 Tab 确认和 Esc 恢复光标不变。 |
| Shift+Tab（VT：`CSI Z`） | 按显示顺序反向预览，不确认。未选择或已在首项时从末项开始，Esc 恢复预览前的文本和光标。 |
| ← / →，Backspace / Delete | 编辑草稿时一次跨过或删除一个完整字素；Shift+←/→ 按同样的边界扩展选区。例如 `👍🏽`、`🇨🇳` 和 `👨‍👩‍👧‍👦` 都只需按一次，不留下修饰符或连接符。 |
| Ctrl+Backspace / Ctrl+Delete，Ctrl+Z / Ctrl+Y | 前两者按光标旁的词边界删除；后两者按编辑记录撤销/重做。连续键入的非空白字符合并为一组；终端粘贴的分组取决于上文的输入路径。纯导航不进撤销栈。确认或边编辑边接管预览是一次可撤销编辑。 |
| Shift+Enter / Ctrl+J，Home / End | 插入换行。每个逻辑续行（包括空行）显示 ` >> ` 提示符；屏幕自动折行不重复显示。提示符不属于命令或编辑器选区。Home / End 到当前逻辑行首/尾，Ctrl+A / Ctrl+E 到整段首/尾。普通多行编辑时，上下键优先移到相邻逻辑行；从空行启动的历史回溯除外。 |
| Shift+方向键、Shift+Home/End，Ctrl+C/X/V | 扩展选区；有选区时复制/剪切，无选区时 Ctrl+C 仍取消整条命令。粘贴替换选区，保留换行和 Tab，过滤其余控制字符。剪贴板被占用而无法复制时不剪掉选区。 |

**Emoji 显示边界**：编辑行和候选面板直接以 Unicode 写入 Windows 控制台，使用 CP936 等旧代码页时也不需要更改 `chcp` 或 `$OutputEncoding`。家庭 emoji 是否合成一个图标、旗帜的外观取决于终端和字体；复合字素的光标列和折行位置仍可能与实际画面不一致。

原有的版本校验、跨 Enter 批读边界和宿主退出码保护仍生效。慢补全响应停止请求后才释放当前 Runspace；普通编辑不会强制抢占正在执行的第三方补全器。VT 中 Esc 紧接 `[int]`、`[string]`、`[200]` 等闭合文本时保留方括号；方向键、BackTab 等可识别的终端按键报告仍优先解码。VT 粘贴会等待结束标记，不按中间的 Enter 提交；超过 4 Mi 个 UTF-16 码元的分帧内容整段丢弃。

### 自动验证

在仓库根目录运行。脚本沿用 Phase 1A 的入口，同时运行 [已有回归与历史示例](tests/Phase1A.cs)、[Phase 1B 编辑回放](tests/Phase1B.cs)、[Phase 2 策略回放](tests/Phase2.cs)、[Phase 3 合并 / Spec 回放](tests/Phase3.cs) 和原生补全探针。历史使用临时文件；剪贴板交互用固定文本替身，不读写系统剪贴板。

```powershell
.\tests\Test-Phase1A.ps1
.\tests\Test-Module.ps1    # 独立进程：启停/卸载、会话隔离、配置校验及示例
.\tests\Test-NativeAdapters.ps1  # 首用、实装 CLI、缓存、所有权、超时/取消和回收
# 上一步构建后，在独立 Windows ConPTY 中运行 Win32 和 VT 两种输入路径
uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py
# 只跑连续拖窗：同一条草稿、普通/宽字提示符、临时失去参照和历史面板
# uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py --resize-only
# 可选：给出可信 carapace.exe 路径，在一次性子会话注册真实 git 桥；测试不会下载/安装
# uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py --carapace C:\path\to\carapace.exe
```

### 两阶段实测（Windows ConPTY）

在上述 PowerShell 7.6.7 / .NET 10.0.13 的 Release 产物上输入 `git sta`。快层同时查内置 Spec 与内存历史，原生端使用会话注册的 git 补全器。丢弃一次预热，每种条件各 5 次，表中为中位数（ms）。

| 原生提供者 | 快层计算 | 本次编辑 → 首个可选网格写入终端 | 同一编辑 → 原生结果到达 |
| :--- | ---: | ---: | ---: |
| 普通 | 0.056 | 0.177 | 22.445 |
| 人为增加 180 ms | 0.062 | 0.180 | 210.787 |

两个延迟以输入线程创建该 revision 为共同起点；首帧只在实际写出该版本的可选候选行后打点，不含键盘传输和终端上屏。快层计算在这个样本中达到 <2 ms 目标。另一个用例让旧原生请求保持运行，仍能在下一个输入版本预览并提交 `git remote get-url`。真实 [carapace 1.8.5](https://github.com/carapace-sh/carapace-bin/releases/tag/v1.8.5) 的 git 桥也验证了静态/原生共存、标签配色和插入文本的尾空格。

### Phase 1B 人工测试清单（WezTerm）

1. **历史筛选与两条分支**：依次执行 `Write-Output hello`、`Write-Output hello2`、`Write-Output hello23`。重新输入第一条但不执行，Ctrl+R 后行内不变且没有高亮。补 `2` 后只保留后两项；↓ 预览最新项，再 Esc 应回到以 `hello2` 结尾的查询。另从 `hello` 选择 `hello23` 并输入 `X`，Esc 应保留 `hello23X`。空行按 ↑、↑、↓ 应只替换行内命令，不弹面板；再 ↓ 应回到空行。在 Ctrl+R 面板中输入几个字，再退格删光，面板应收起。
2. **多行和真实剪贴板**：默认模式输入 `Write-Output one`，Shift+Enter 后输入 `Write-Output two`。用 Shift+方向选几个无敏感内容的字符，依次试 Ctrl+C / Ctrl+V、Ctrl+Z / Ctrl+Y；观察换行、选区和光标。最终 Enter 才执行。可顺手试 Ctrl+Backspace / Ctrl+Delete 的终端映射。
3. **终端发起的粘贴**：用 `.\Start-Poc.ps1 -VtInput` 启动，使用终端的粘贴快捷键粘入上述两条无害命令。按 Enter 前没有命令输出；Ctrl+Z / Ctrl+Y 可整段撤销/恢复。执行后再按 Ctrl+R 查询，应当只有一条完整的多行历史记录对应这次执行。

### Phase 2 人工验收（终端可见效果）

1. 在常用 pwsh 中按第 2 节导入模块。提示符应保持原样，默认编辑手感不变；最后用 `Disable-PSAutocomplete` 切回原读行。
2. 模块启用时加载 `examples/compact.psd1`；执行两条有共同前缀的无害命令，再输入前缀。查看上方历史、下方补全和 TokyoNight 配色；Ctrl+G 进入历史且可选中。用 `Set-PSAutocompleteOption -Reset` 恢复默认。

### Phase 3 人工验收（只看新交互）

1. 在新的 pwsh 导入构建产物，输入 `git sta`，不执行。↓ 可立即预览 `git status`；后续原生候选到达不应跳选，Esc 回到 `git sta`。要观察慢速合并，可在该临时会话先运行以下注册（不放入 profile）：
   ```powershell
   Register-ArgumentCompleter -Native -CommandName git -ScriptBlock { param($word); if ($word -eq 'sta') { Start-Sleep -Seconds 1; 'stage-late' } }
   ```
2. 按第 3.3 节注册 `examples/teamctl.json`，输入 `teamctl build --profile r`，选择 `release candidate`。Tab 确认后应只填入带引号的参数值，不执行；结束用 Ctrl+C 清行。也可试内置 `agy --effort xh`。

## 5. 后续开发顺序

**Phase 4 — 兼容性与发布**：扩展 Windows Terminal / WezTerm / Alacritty 的实测矩阵，完善安装、回退与发布说明。重点包括窄屏缩放、长行折行、复合字素（如家庭 emoji）的显示列宽，以及更多 PowerShell provider / 路径引用组合。
