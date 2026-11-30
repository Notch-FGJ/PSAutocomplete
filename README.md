# PSAutocomplete

运行在 Windows `pwsh` 进程内的实时补全与行编辑 PoC。直接接管 `PSConsoleHostReadLine`，在提示符下方显示类似 `zsh-autocomplete` 的多列候选，不需要外层 PTY 代理。

**当前实现：Phase 1B（历史筛选与行编辑）。** 默认延用已验收的 Win32 输入、实时预览和两步确认。历史列表可以边打字边筛，不再自动填入首项；编辑器支持多行、选区、按词删除和撤销。需要终端发起的多行粘贴时，可显式启用 VT 输入。

| 已验证环境 | 证据范围 |
| :--- | :--- |
| Windows / PowerShell 7.7.0 / WezTerm（原 PoC 交互记录） | 实时网格、方向键预览、原位编辑与历史切换。 |
| Windows / PowerShell 7.6.7 / .NET 10.0.13 | Release 构建、编辑状态机回放、原生命令名和 `uv`、`fd`、`rg`、`dotnet` 五组补全探针，以及成功/异常/取消后的退出码。 |
| 同机独立 Windows ConPTY（固定输入驱动） | Win32：中文与 emoji、跨提示符输入、取消、修饰键和多行编辑。VT：括号粘贴、撤销/重做、多行历史回放，提交后由另一个控制台读取者取走尾随输入。真实输入法、系统剪贴板和终端显示手感由人工验收。 |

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
    ├── LineBuffer.cs              # 多行文本、光标、选区和按词编辑
    ├── EditJournal.cs             # 有界撤销/重做，菜单导航不产生文本编辑记录
    ├── InputLayout.cs             # 文本偏移与物理行列映射、选区绘制
    ├── WindowsClipboard.cs        # 用户显式请求的 Unicode 文本复制/粘贴
    ├── VtInputDecoder.cs          # 可选 VT 键盘及括号粘贴分帧，共用同一编辑状态机
    ├── TextWidth.cs               # 按 Rune 计算列宽（含 CJK 双宽）、截断与对齐
    └── HistoryStore.cs            # 独立 JSONL 历史，一条命令（含多行）占一条记录
```

### 快速启动与诊断

从仓库根目录运行。输入层依赖 Win32 控制台，脚本启动 `pwsh.exe`；从源码构建需要支持 `net10.0` 的 SDK（如 .NET 10 SDK），加载 DLL 则取决于 **`pwsh` 自身的运行时**。[微软的版本对照表](https://learn.microsoft.com/en-us/powershell/scripting/install/powershell-support-lifecycle#powershell-end-of-support-dates)列出 PowerShell 7.4 / 7.5 / 7.6 分别使用 .NET 8 / 9 / 10，不能从编译期引用推断整个 7.x 都兼容。

> **历史文件：** PoC 只读写 `%LOCALAPPDATA%\PSAutocomplete\history.jsonl`，不读取、迁移或修改日常 PSReadLine 历史。第一次使用时历史为空。每条非空命令以一个 JSON 字符串保存；CRLF/CR 统一为 LF，保留空行、首尾空白和反引号。原单行记录无需迁移。尚无敏感命令过滤，请勿输入不希望落盘的内容。

```powershell
.\Start-Poc.ps1           # 必要时构建，启动独立 pwsh；输入 exit 退出
.\Start-Poc.ps1 -Rebuild  # 强制重新编译并启动
.\Start-Poc.ps1 -VtInput  # 可选：让支持 Bracketed Paste 的终端安全发送整段文本
```

| 输入方式 | 换行与粘贴 |
| :--- | :--- |
| 默认 Win32 | 保留真实虚拟键码和修饰键。用 `Shift+Enter` / `Ctrl+J` 换行；发给编辑器的 `Ctrl+V` 从剪贴板一次性插入，不执行。 |
| `-VtInput` | 只在读行期间启用 Bracketed Paste。支持该协议的终端可用自己的粘贴快捷键，一整段（含换行）只产生一次编辑。稳定的换行键是 `Ctrl+J`（LF）。实测 Win32 按键报告经 ConPTY 转成 VT 时，`Ctrl+Enter` 也发 LF，`Shift+Enter` 发普通回车 CR（确认或提交）。若终端直接发送独立的 Shift+Enter 报告（如 CSI `13;2u`），仍会插入换行。 |

**终端粘贴与编辑器读取剪贴板是两条路径。** 默认 Win32 读法下 ConPTY 会去掉括号标记，终端粘贴像连续键入：例如粘入 `Write-Output two`，按一次 Ctrl+Z 只撤回 `two`，前面的命令和空格保留。终端粘贴多行还可能等同于逐行按 Enter。发给编辑器的 Ctrl+V 和 VT 括号粘贴都有整段边界，各可一次撤回。PoC 不用输入速度猜测粘贴。VT 路径不请求 Win32 键盘报告，以免把已入队的编码串留给接下来的控制台程序。

在 PoC 会话中可运行以下探针。`Host.ps1` 在找到相应 CLI 时注册实验补全器；输出为各输入的原生匹配数和探针耗时，不含键盘或终端绘制耗时。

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
- **可配置项规划**：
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

## 4. 当前能力与阶段验收

### Phase 1B 的交互约定

| 操作 | 结果 |
| :--- | :--- |
| 普通空行 ↑ / ↓ | ↑ 直接在行内回溯项目历史，不显示面板；继续 ↑ 向旧、↓ 向新，最旧处停住，越过最新一条回到空行。即使取到多行命令，继续按键仍按整条回溯；Enter 一次提交，直接编辑则接管文本。 |
| Ctrl+R；或普通非空单行编辑时 ↑ 打开历史 | 保留查询与光标，只列结果，不选首项。显式在空行按 Ctrl+R 仍列出历史。编辑时实时重筛：删到空行自动收起；只要还有字符（含空格），即使零命中也保持面板。排序为最近优先的前缀匹配，再排子串匹配。 |
| 历史中 ↑ / ↓ | 手动选中后才把候选预览到行内。直接 Esc / Ctrl+R 退出并恢复选择前的查询；打字则接管画面中的预览，再用新文本筛历史。左右键接管并退出历史。多行命令在列表中用 ↵ 表示换行，选中时填入原命令。 |
| Tab / Enter | 有候选选中时只确认，不执行；没有选中项时 Enter 提交当前缓冲区。原网格的方向键预览、单候选 Tab 确认和 Esc 恢复光标不变。 |
| Ctrl+Backspace / Ctrl+Delete，Ctrl+Z / Ctrl+Y | 前两者按光标旁的词边界删除；后两者按编辑记录撤销/重做。连续键入的非空白字符合并为一组；终端粘贴的分组取决于上文的输入路径。纯导航不进撤销栈。确认或边编辑边接管预览是一次可撤销编辑。 |
| Shift+Enter / Ctrl+J，Home / End | 插入换行。每个逻辑续行（包括空行）显示 ` >> ` 提示符；屏幕自动折行不重复显示。提示符不属于命令或编辑器选区。Home / End 到当前逻辑行首/尾，Ctrl+A / Ctrl+E 到整段首/尾。普通多行编辑时，上下键优先移到相邻逻辑行；从空行启动的历史回溯除外。 |
| Shift+方向键、Shift+Home/End，Ctrl+C/X/V | 扩展选区；有选区时复制/剪切，无选区时 Ctrl+C 仍取消整条命令。粘贴替换选区，保留换行和 Tab，过滤其余控制字符。剪贴板被占用而无法复制时不剪掉选区。 |

原有的版本校验、跨 Enter 批读边界和宿主退出码保护仍生效。慢补全响应停止请求后才释放当前 Runspace；普通编辑不会强制抢占正在执行的第三方补全器。VT 粘贴会等待结束标记，不按中间的 Enter 提交；超过 4 Mi 个 UTF-16 码元的分帧内容整段丢弃。

### 自动验证

在仓库根目录运行。脚本沿用 Phase 1A 的入口，同时运行 [已有回归与历史示例](tests/Phase1A.cs)、[Phase 1B 编辑回放](tests/Phase1B.cs) 和原生补全探针。历史使用临时文件；剪贴板交互用固定文本替身，不读写系统剪贴板。

```powershell
.\tests\Test-Phase1A.ps1
# 上一步构建后，在独立 Windows ConPTY 中运行 Win32 和 VT 两种输入路径
uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py
```

### Phase 1B 人工测试清单（WezTerm）

1. **历史筛选与两条分支**：依次执行 `Write-Output hello`、`Write-Output hello2`、`Write-Output hello23`。重新输入第一条但不执行，Ctrl+R 后行内不变且没有高亮。补 `2` 后只保留后两项；↓ 预览最新项，再 Esc 应回到以 `hello2` 结尾的查询。另从 `hello` 选择 `hello23` 并输入 `X`，Esc 应保留 `hello23X`。空行按 ↑、↑、↓ 应只替换行内命令，不弹面板；再 ↓ 应回到空行。在 Ctrl+R 面板中输入几个字，再退格删光，面板应收起。
2. **多行和真实剪贴板**：默认模式输入 `Write-Output one`，Shift+Enter 后输入 `Write-Output two`。用 Shift+方向选几个无敏感内容的字符，依次试 Ctrl+C / Ctrl+V、Ctrl+Z / Ctrl+Y；观察换行、选区和光标。最终 Enter 才执行。可顺手试 Ctrl+Backspace / Ctrl+Delete 的终端映射。
3. **终端发起的粘贴**：用 `.\Start-Poc.ps1 -VtInput` 启动，使用终端的粘贴快捷键粘入上述两条无害命令。按 Enter 前没有命令输出；Ctrl+Z / Ctrl+Y 可整段撤销/恢复。执行后再按 Ctrl+R 查询，应当只有一条完整的多行历史记录对应这次执行。

## 5. 后续开发顺序

窄屏缩放、长行折行、复合字素（如家庭 emoji）的显示列宽，以及带引号路径的补全仍需覆盖。

1. **Phase 2 — 模块化与配置**：封装可启停的 PowerShell 模块，接入键位、布局、主题和历史策略。
2. **Phase 3 — 两阶段补全与 CLI Spec**：按第 3.3 节的两种延迟分别验收，再接入 `git`、`agy` 等扩展。
3. **Phase 4 — 兼容性与发布**：扩展 Windows Terminal / WezTerm / Alacritty 的实测矩阵，完善安装、回退与发布说明。
