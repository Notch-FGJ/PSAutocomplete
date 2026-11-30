# PSAutocomplete

运行在 Windows `pwsh` 进程内的实时补全与单行编辑 PoC。直接接管 `PSConsoleHostReadLine`，在提示符下方显示类似 `zsh-autocomplete` 的多列候选，不需要外层 PTY 代理。

**当前实现：Phase 1A（单行输入正确性）。** 保留独立输入/绘制线程和当前 Runspace 上的原生补全。网格预览、确认、接管编辑和历史切换沿用 PoC 交互；历史改为项目独立存储。第 4 节列出回归覆盖和人工验收步骤。

| 已验证环境 | 证据范围 |
| :--- | :--- |
| Windows / PowerShell 7.7.0 / WezTerm（原 PoC 交互记录） | 实时网格、方向键预览、原位编辑与历史切换。 |
| Windows / PowerShell 7.6.7 / .NET 10.0.13 | Release 构建、编辑状态机回放、原生命令名和 `uv`、`fd`、`rg`、`dotnet` 五组补全探针，以及成功/异常/取消后的退出码。 |
| 同机独立 Windows ConPTY（固定输入驱动） | 连续中文与 emoji、Enter 后的数据留给另一个控制台读取者、慢补全中 Ctrl+C 后继续输入。输入法候选窗和终端显示手感由人工验收。 |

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

## 2. 当前 PoC 架构与实现现状

### 输入线程与宿主线程

`Reader.ReadLine()` 让独立线程处理 Win32 输入与 VT 绘制，宿主线程留在当前 Runspace 中执行原生补全，以便访问当前会话的变量和已注册的 completer。

```text
Start-Poc.ps1 -> pwsh -NoProfile -> Host.ps1 -> PSConsoleHostReadLine -> Reader.ReadLine()

输入 / 绘制线程                               宿主线程 (当前 Runspace)
ReadConsoleInputW -> 编辑缓冲区               等待请求，保留一个待处理槽位
                    -- 文本、光标、Revision -> CommandCompletion.CompleteInput
菜单预览、语法高亮  <- 候选、替换范围、Revision --
VT 绘制
```

[CompletionEngine](src/PSAutocomplete/CompletionEngine.cs) 的 **Latest-Wins 只覆盖尚未开始的请求**：宿主被唤醒后留出 18 ms 合并窗口，普通编辑不会抢占正在运行的补全器。[LineEditor](src/PSAutocomplete/LineEditor.cs) 在每次编辑时立即让旧结果失效，一批按键只发送最后一次请求。等待期间可以继续显示原网格，但不能选取其中的过期候选。结束当前行时请求停止活动管道，再将 Runspace 交还给宿主。

### 目录结构

```text
PSAutocomplete/
├── Start-Poc.ps1                  # 检测变更 -> dotnet build -> 启动独立 pwsh (-NoProfile)
├── Host.ps1                       # 设置 UTF-8、内存加载 DLL (不锁文件)、注册实验 CLI 补全、接管 PSConsoleHostReadLine
└── src/PSAutocomplete/
    ├── PSAutocomplete.csproj      # net10.0 类库，PowerShellStandard.Library 仅供编译期引用
    ├── Reader.cs                  # 双线程编排、读入批次、退出回收、RunCompletionProbes 诊断入口
    ├── LineEditor.cs              # 输入线程和回放测试共用的按键、预览及补全版本状态机
    ├── CompletionEngine.cs        # Latest-Wins 单槽覆盖队列 + 宿主线程原生 CompleteInput 执行与退出回收
    ├── ConsoleInterop.cs          # Win32 ConsoleMode 接管 (含 Ctrl+C / VT 输出) + WaitForMultipleObjects / ReadConsoleInputW
    ├── TerminalRenderer.cs        # Catppuccin Mocha 着色、VT 同步输出绘制、底部滚屏锚点修正、Tooltip 底栏
    ├── MenuState.cs               # 单区切换状态机 (Hidden / CompletionGrid / HistoryList)、网格行列与翻页滚动
    ├── SyntaxHighlighter.cs       # 基于无 Runspace 依赖的 Parser.ParseInput 提供实时语法高亮
    ├── LineBuffer.cs              # 单行缓冲区与基础光标/删词操作
    ├── TextWidth.cs               # 按 Rune 计算列宽（含 CJK 双宽）、截断与对齐
    └── HistoryStore.cs            # 独立的单行 JSONL 历史，支持前缀/子串过滤
```

### 快速启动与诊断

从仓库根目录运行。输入层依赖 Win32 控制台，脚本启动 `pwsh.exe`；从源码构建需要支持 `net10.0` 的 SDK（如 .NET 10 SDK），加载 DLL 则取决于 **`pwsh` 自身的运行时**。[微软的版本对照表](https://learn.microsoft.com/en-us/powershell/scripting/install/powershell-support-lifecycle#powershell-end-of-support-dates)列出 PowerShell 7.4 / 7.5 / 7.6 分别使用 .NET 8 / 9 / 10，不能从编译期引用推断整个 7.x 都兼容。

> **历史文件：** PoC 只读写 `%LOCALAPPDATA%\PSAutocomplete\history.jsonl`，不读取、迁移或修改日常 PSReadLine 历史。第一次使用时历史为空。每条非空单行命令以 JSON 字符串保存，保留首尾空白和反引号；多行记录跳过。尚无敏感命令过滤，请勿输入不希望落盘的内容。

```powershell
.\Start-Poc.ps1           # 必要时构建，启动独立 pwsh；输入 exit 退出
.\Start-Poc.ps1 -Rebuild  # 强制重新编译并启动
```

在 PoC 会话中可运行以下探针。`Host.ps1` 在找到相应 CLI 时注册实验补全器；输出为各输入的原生匹配数和探针耗时，不含键盘或终端绘制耗时。

```powershell
[PSAutocomplete.Reader]::RunCompletionProbes(@('Get-Ch', 'uv run --a', 'fd --ex', 'rg --co', 'dotnet bu'))
```

---

## 3. 正式版需求与可配置化设计

### 3.1 交互与键位模型（均应支持配置覆盖）

- **默认实时行为**：
  - 键入字符时下方实时展示多列平铺补全网格；
  - 方向键移动选择候选项（补全或历史）时，**实时预览填入命令行**，同时保存进入选择前的原始输入基准；
  - **随时无缝接手编辑**：预览填入后，直接打字、敲空格、退格、删词或在历史模式下左右移动光标，直接保留当前已填入内容继续编辑；
  - **确认与执行分离**：有选中项时 `Tab` 与 `Enter` 均确认填入并继续编辑；无选中项时 `Enter` 提交执行；
  - **一键撤销与切换**：`Esc` 撤销预览并还原进入选择前的原始输入；支持历史与补全列表的顺滑互切（如 `↑` / `Ctrl+R` / `Esc`）。
- **可配置项规划**：
  - `EnterBehaviorWhenSelected`: `Confirm`（默认，同 `Tab`）| `ConfirmAndExecute` | `ExecuteHistoryOnly`
  - `LiveInsertOnNavigate`: `true`（默认）| `false`
  - `AutoAppendDirectorySeparator`: `true`（默认，选中目录自动补 `\` 并展开下级）| `false`
  - 自定义 KeyMap（允许重绑导航、切换历史、确认、撤销、清行、选区等快捷键）。

### 3.2 面板排版与外观（可配置）

- **布局模式 (`LayoutMode`)**：
  - `SinglePaneSwitch`：默认平铺补全网格，按 `↑` / `Ctrl+R` 切换至历史列表（当前 PoC 默认）；
  - `StackedSections`：上方紧凑历史 + 下方平铺补全网格同屏展示（更贴近经典 `zsh-autocomplete`）；
  - 可配置最大显示行数、单列最大宽度、最大列数、是否显示底部 Tooltip 说明栏与顶部快捷键提示栏。
- **主题与符号 (`Theme` / `GlyphMode`)**：
  - 内置多套主题（如 `Terminal16` 继承终端配色、`CatppuccinMocha`、`TokyoNight`、自定义 RGB 映射）；
  - 符号集支持 `Unicode` / `NerdFont` / `Ascii` 降级。

### 3.3 补全引擎与扩展机制

- **两阶段刷新（规划，当前 PoC 只有 Native Tier）**：
  - **Fast Tier**：先提供当前输入对应的可选候选，来源为内存历史、静态 CLI Spec 或轻量缓存。`<2 ms` 是快层计算的待测目标，不是已测得的按键到显示延迟。
  - **Native Tier**：在宿主线程运行 `CommandCompletion.CompleteInput`，按同一输入版本合并原生与快层结果，过期结果丢弃。
  - **测量口径**：从同一次编辑起分别记录「首个当前版本候选可见且可选」和「当前版本原生结果到达」的时间，覆盖慢补全器场景。
- **可扩展命令定义层**：
  - 提供清晰、文档化的声明式 Spec 格式（如 JSON/YAML，支持子命令树、flags、简短描述、参数值类型如路径/动态提供者），便于用户按需启用内置常用 CLI（如 `git`、`agy`、`docker`、`kubectl` 等）或自定义私有命令补全。
  - 用户自行注册的 `Register-ArgumentCompleter` 与第三方补全桥（如 `carapace`）列入兼容性验证。

### 3.4 编辑能力与历史管理

- **行编辑补齐**：
  - 完整词级与行级编辑：`Ctrl+Backspace`、`Ctrl+Delete`、`Ctrl+Left/Right`、`Ctrl+W/U/K`、`Ctrl+A/E`；
  - 撤销 / 重做栈 (`Ctrl+Z` / `Ctrl+Y`)；
  - 多行命令编辑（如 `Shift+Enter` 换行、多行历史回放与正确光标映射）；
  - 文本选区与剪贴板（`Shift+方向`、`Ctrl+C` 有选区复制/无选区取消、`Bracketed Paste` 正确处理多行粘贴）。
- **历史策略（可配置）**：
  - 保持独立历史为默认值；实现写入前过滤和 PSReadLine 格式的保真回读后，再开放共享读写选项；
  - 开放过滤钩子 / 策略配置（如 `SkipCommands`、`MemoryOnlyCommands`、忽略正则、最大条数与去重策略），支持前缀/子串/模糊匹配排序。

### 3.5 模块封装与分发

- 从当前 `Host.ps1` 原型演进为标准 PowerShell 二进制模块（`PSAutocomplete.psd1` + 公开命令如 `Enable-PSAutocomplete`、`Disable-PSAutocomplete`、`Set-PSAutocompleteOption`、`Get-PSAutocompleteOption`、`Register-PSAutocompleteSpec`）；
- 支持通过 `Import-Module PSAutocomplete` 一行启用，支持加载 JSON/PSD1 配置文件，支持按需一键回退原生 PSReadLine；
- 面向公开仓库完善 README、安装指南（PowerShell Gallery / GitHub Releases）、示例配置与自动化测试。

---

## 4. Phase 1A：新增能力与验证

| 能力 | 可观察行为 |
| :--- | :--- |
| 快打时安全预览 | 文本、光标和版本均匹配才可选取或确认。旧网格刷新时保持可见但不可选；Esc 关闭菜单后，迟到的结果不会重新打开它。 |
| 跨提示符不吞输入 | [控制台批读](src/PSAutocomplete/ConsoleInterop.cs)先查看队列，只取到可能结束当前行的按键。Enter 或 Ctrl+C 后的普通按键仍在系统队列中；一个按键记录内多出来的 Enter 重复次数留给下一次读行。 |
| 慢补全取消与退出码 | Ctrl+C 可停止响应 PowerShell 停止请求的补全器；其结果不会进入下一行。补全成功、异常、取消都会恢复用户的 `$LASTEXITCODE`，也保留变量原本不存在或为 null 的状态。不响应停止的同步提供者仍须返回才能释放当前 Runspace。 |
| 中文和代理对 | 独立 ConPTY 中每个“中”实际产生两条记录：虚拟键码 0、同一字符、一次按下和一次释放。成对事件只插入一次，无对应按下的匿名字符释放仍可输入。UTF-16 代理对完整时才填入，光标、退格和 Delete 不会将它拆开。 |
| 历史与 CLI 补全 | [独立历史](src/PSAutocomplete/HistoryStore.cs)原样回放单行命令，不再把多行压平。`dotnet` 使用相对当前命令的光标位置，前面有其他语句时仍能在行中补全。 |

### 自动验证

在仓库根目录运行。主套件使用独立 `pwsh -NoProfile` 和临时历史文件；不修改调用者的提示符、补全器或历史。

```powershell
.\tests\Test-Phase1A.ps1
# 可选：主套件构建后，在独立 ConPTY 中验证真实控制台读写（pywinpty 仅供测试）
uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py
```

[编辑回放](tests/Phase1A.cs)包括历史和补全的方向键预览、Esc 恢复原文和光标、直接打字/删词接管、单候选 Tab 以及有选中项时 Enter 只确认。[宿主测试](tests/Test-Phase1A.ps1)检查原生结果和退出码；[ConPTY 测试](tests/ConPtySmoke.py)让另一个控制台读取者实际接收 Enter 后面的输入。

### 人工测试清单（WezTerm）

启动 `.\Start-Poc.ps1` 后，重点观察自动化看不到的手感：

1. **输入法**：在 `Write-Output ` 后用自己的中文 IME 连续提交两次“中”，再输入一个 😀。应只看到 `中中😀`，左右移动、退格应以整个 emoji 为单位。
2. **网格和接管**：输入 `Get-C`，用 ↓ / → 切换预览，Esc 应恢复 `Get-C`。再次选择后按 Enter 应留在同一提示符；直接敲空格或退格应接着预览内容编辑。快打后立即 Tab 不应填入旧词或留下多余后缀。
3. **历史切换**：先分别执行 `Write-Output phase1a-one`、`Write-Output phase1a-two`。输入共同前缀，用 Ctrl+R / ↑ 进入历史，↓ 切换；Esc 应还原前缀，← 应保留历史预览并进入编辑。

## 5. 后续开发顺序

窄屏缩放、长行折行、复合字素（如家庭 emoji）的显示列宽，以及带引号路径的补全仍需覆盖。

1. **Phase 1B — 行编辑能力**：补齐按词删除、撤销/重做，再扩展多行编辑、选区和 Bracketed Paste。
2. **Phase 2 — 模块化与配置**：封装可启停的 PowerShell 模块，接入键位、布局、主题和历史策略。
3. **Phase 3 — 两阶段补全与 CLI Spec**：按第 3.3 节的两种延迟分别验收，再接入 `git`、`agy` 等扩展。
4. **Phase 4 — 兼容性与发布**：扩展 Windows Terminal / WezTerm / Alacritty 的实测矩阵，完善安装、回退与发布说明。
