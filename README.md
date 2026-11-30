# PSAutocomplete

运行在 Windows `pwsh` 进程内的实时补全与单行编辑 PoC。直接接管 `PSConsoleHostReadLine`，在提示符下方显示类似 `zsh-autocomplete` 的多列候选，不需要外层 PTY 代理。

**当前结论：保留双线程和当前 Runspace 的设计。** 常规交互路径已跑通；下一里程碑是保证快打、慢补全和切换提示符时不改错命令、不丢输入、不覆盖宿主的退出码。

| 已验证环境 | 证据范围 |
| :--- | :--- |
| Windows / PowerShell 7.7.0 / WezTerm（原 PoC 交互记录） | 输入时显示网格、方向键预览填入、接管编辑、历史与补全切换。中文 IME 重复输入另见第 4 节。 |
| Windows / PowerShell 7.6.7 / .NET 10.0.13（非交互验证） | Release 构建 0 警告、0 错误；原生命令名和 `uv`、`fd`、`rg`、`dotnet` 五组探针均有命中。未在此环境复测终端绘制或 IME。 |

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

[CompletionEngine](src/PSAutocomplete/CompletionEngine.cs#L74-L112) 的 **Latest-Wins 只覆盖尚未开始的请求**。宿主被唤醒后留出 18 ms 合并窗口；新请求不会打断已经运行的补全器。受控探针中，第 1 个补全器等待期间连续提交第 2、3 个请求，释放第 1 个后引擎依次返回 `1, 3`。输入线程在收结果时检查 `Revision`，但选择旧菜单项还有另一条路径，见第 4 节。

### 目录结构

```text
PSAutocomplete/
├── Start-Poc.ps1                  # 检测变更 -> dotnet build -> 启动独立 pwsh (-NoProfile)
├── Host.ps1                       # 设置 UTF-8、内存加载 DLL (不锁文件)、注册实验 CLI 补全、接管 PSConsoleHostReadLine
└── src/PSAutocomplete/
    ├── PSAutocomplete.csproj      # net10.0 类库，PowerShellStandard.Library 仅供编译期引用
    ├── Reader.cs                  # 双线程编排、键位分发、实时预览填入状态机、RunCompletionProbes 诊断入口
    ├── CompletionEngine.cs        # Latest-Wins 单槽覆盖队列 + 宿主线程原生 CompleteInput 执行与退出回收
    ├── ConsoleInterop.cs          # Win32 ConsoleMode 接管 (含 Ctrl+C / VT 输出) + WaitForMultipleObjects / ReadConsoleInputW
    ├── TerminalRenderer.cs        # Catppuccin Mocha 着色、VT 同步输出绘制、底部滚屏锚点修正、Tooltip 底栏
    ├── MenuState.cs               # 单区切换状态机 (Hidden / CompletionGrid / HistoryList)、网格行列与翻页滚动
    ├── SyntaxHighlighter.cs       # 基于无 Runspace 依赖的 Parser.ParseInput 提供实时语法高亮
    ├── LineBuffer.cs              # 单行缓冲区与基础光标/删词操作
    ├── TextWidth.cs               # 按 Rune 计算列宽（含 CJK 双宽）、截断与对齐
    └── HistoryStore.cs            # 直接读写默认 ConsoleHost_history.txt，支持前缀/子串过滤
```

### 快速启动与诊断

从仓库根目录运行。输入层依赖 Win32 控制台，脚本启动 `pwsh.exe`；从源码构建需要支持 `net10.0` 的 SDK（如 .NET 10 SDK），加载 DLL 则取决于 **`pwsh` 自身的运行时**。[微软的版本对照表](https://learn.microsoft.com/en-us/powershell/scripting/install/powershell-support-lifecycle#powershell-end-of-support-dates)列出 PowerShell 7.4 / 7.5 / 7.6 分别使用 .NET 8 / 9 / 10，不能从编译期引用推断整个 7.x 都兼容。

> **运行前注意历史文件：** `-NoProfile` 不加载日常配置，但 PoC 会向 `%APPDATA%\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt` 直接追加非空命令，绕过 PSReadLine 的历史过滤。当前启动器没有独立历史开关，请勿在 PoC 中输入敏感命令。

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
  - 下一里程碑默认使用独立历史文件；支持保真回读和写入前过滤之后，再将 PSReadLine 共享读写作为显式选项；
  - 开放过滤钩子 / 策略配置（如 `SkipCommands`、`MemoryOnlyCommands`、忽略正则、最大条数与去重策略），支持前缀/子串/模糊匹配排序。

### 3.5 模块封装与分发

- 从当前 `Host.ps1` 原型演进为标准 PowerShell 二进制模块（`PSAutocomplete.psd1` + 公开命令如 `Enable-PSAutocomplete`、`Disable-PSAutocomplete`、`Set-PSAutocompleteOption`、`Get-PSAutocompleteOption`、`Register-PSAutocompleteSpec`）；
- 支持通过 `Import-Module PSAutocomplete` 一行启用，支持加载 JSON/PSD1 配置文件，支持按需一键回退原生 PSReadLine；
- 面向公开仓库完善 README、安装指南（PowerShell Gallery / GitHub Releases）、示例配置与自动化测试。

---

## 4. 已知缺陷与证据

| 优先级 / 问题 | 触发条件与影响 | 证据与定位 |
| :--- | :--- | :--- |
| P1 旧候选改错命令 | `Get-Ch` 已显示 `Get-ChildItem`，再输入 `i` 后立即按 Tab。旧候选的替换长度仍为 6，填入后变成 `Get-ChildItemi`。 | DLL 组件回放；[选择入口](src/PSAutocomplete/MenuState.cs#L111-L120)和[预览替换](src/PSAutocomplete/Reader.cs#L91-L102)没有校验候选所对应的文本、光标和版本。 |
| P1 回车吞掉同批后续输入 | 若 `one`、Enter、`two` 在一次批读中，提交 `one` 后直接退出循环；`two` 已从控制台队列读出，却没有交给下一次读取。 | 由[批读与遍历](src/PSAutocomplete/Reader.cs#L202-L209)及[提交分支](src/PSAutocomplete/Reader.cs#L329-L341)确认的控制流边界，尚待整批事件回放。 |
| P1 补全改写退出码 | 将 `$LASTEXITCODE` 设为 `47`，仅运行 `dotnet --vers` 补全探针，退出码变为 `0`。 | 当前 Runspace 实测；[dotnet 补全器](Host.ps1#L44-L49)在[宿主补全管道](src/PSAutocomplete/CompletionEngine.cs#L117-L133)内调用了原生程序。 |
| P1 历史共享且回读失真 | 除了直接写日常历史，载入时还会把换行替换为空格。临时文件中第一行 `Write-Output 1 # note`、第二行 `Write-Output 2`，回读后第二条语句变成了注释。 | 临时文件往返实测；[路径与追加](src/PSAutocomplete/HistoryStore.cs#L17-L42)、[续行解码](src/PSAutocomplete/HistoryStore.cs#L101-L116)。 |
| P2 删除半个 Unicode 字符 | 对 `😀` 退格一次，缓冲区留下一个孤立的 UTF-16 高代理项。 | DLL 组件实测；[退格、删除和移动](src/PSAutocomplete/LineBuffer.cs#L34-L64)以 UTF-16 码元为单位。 |
| P2 复合命令中的 `dotnet` 光标错位 | 在 `dotnet bu --help` 的 `bu` 后探测有 3 项；前置 `'x'; ` 后同一位置无匹配。局部命令长短不变，传给 CLI 的位置却从 `9` 变为 `14`。 | 原生探针及位置对照；[Host.ps1](Host.ps1#L44-L49)将整行光标位置与局部命令文本配对。 |

**中文 IME：已有症状，事件序列待核实。** 原 PoC 在 Windows 11 / WezTerm 遇到输入“中”显示“中中”。[按键过滤](src/PSAutocomplete/Reader.cs#L221-L225)会放行虚拟键码为 0 且带字符的 KeyUp；如果同一提交也有带字的 KeyDown，就会插入两次。先用固定测试字记录真实的按下/释放、虚拟键码、字符和重复计数，再用事件回放决定过滤策略，避免误丢只在释放时提交的字符。

**其余边界：** `Ctrl+Backspace` / `Ctrl+Delete` 尚未按词删除；撤销/重做、多行编辑、选区和 Bracketed Paste 尚待实现。窄屏缩放、长行折行、带引号的路径和字符转义仍需覆盖。仓库内现有的是 `RunCompletionProbes` 冒烟入口，上述组件回放不是已纳入仓库的回归套件。

---

## 5. 开发顺序与验收条件

### Phase 1A — 单行输入正确性（下一里程碑）

保留现有双线程架构。用可控的输入批次、补全返回顺序和临时历史文件验证以下行为：

| 场景 | 通过条件 |
| :--- | :--- |
| 快打或移动光标后立即 Tab / ↓；预览后 Esc 或继续输入 | 只可选择和确认与原始输入文本、光标、版本对应的候选，包括同一批按键内的编辑。Esc 恢复预览前的文本和光标，直接打字则接管预览内容。 |
| 一批按键跨越 Enter | 只提交 Enter 之前的命令，后续输入保留给下一次读取，不丢失、不重复。 |
| 旧补全器未返回时继续编辑或 Ctrl+C | 仍可编辑、取消并进入下一提示符；迟到的结果不会更改当前行或重新打开已撤销的菜单。 |
| 原生补全器成功、失败或被取消 | 读取下一条命令时，`$LASTEXITCODE` 仍是上一次用户命令留下的值。 |
| 历史读写 | PoC 默认不写日常历史；被回放的命令与保存文本一致。单行阶段可跳过多行记录，不得将它压平后当成另一条命令执行。 |
| 输入字符与补全位置 | 中文 IME 的一次提交只插入一次；移动、退格和删除不会拆开代理对；`dotnet` 在复合命令中按局部光标返回候选。 |

仅真实 IME 采样和终端显示效果需要交互验证，确定的按键与状态转换优先自动回放。

### 后续阶段

1. **Phase 1B — 行编辑能力**：补齐按词删除、撤销/重做，再扩展多行编辑、选区和 Bracketed Paste。
2. **Phase 2 — 模块化与配置**：封装可启停的 PowerShell 模块，接入键位、布局、主题和历史策略。
3. **Phase 3 — 两阶段补全与 CLI Spec**：按第 3.3 节的两种延迟分别验收，再接入 `git`、`agy` 等扩展。
4. **Phase 4 — 兼容性与发布**：扩展 Windows Terminal / WezTerm / Alacritty 的实测矩阵，完善安装、回退与发布说明。
