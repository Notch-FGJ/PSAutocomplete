# 快捷键与配置参考

本文档提供 PSAutocomplete 的完整快捷键列表、Win32/VT 输入模式差异和全部会话配置项。快速上手与常见示例见根目录 [README.md](../README.md)。

---

## 1. 默认交互与快捷键

所有默认键位均可通过 `KeyMap` 覆盖；自定义键位映射后，面板标题栏会自动隐藏默认快捷键提示以免误导。完整动作名见 [KeyBindings.cs](../src/PSAutocomplete/KeyBindings.cs)。

| 操作 | 默认行为 |
| :--- | :--- |
| 键入字符 | 下方实时显示多列补全网格，行尾无选区时以暗色显示最新单行内联幽灵历史建议；历史模式下实时重筛（删到空行自动收起；保留非空字符时即使零命中也保持面板）。 |
| `↓` / `→` / `←` / `↑`（网格中） | 实时预览填入候选并记住选择前的原始查询与光标；在预览中直接打字、敲空格或退格即接管当前内容继续编辑。 |
| `PageUp` / `PageDown` | 在多页补全网格或历史列表中按可见页步进翻页并实时预览。 |
| 行尾 `→` / `End`；`Ctrl+Right` / `Alt+F` | 当行尾存在内联幽灵历史建议时，前者整行采纳、后者逐词采纳（可 `Ctrl+Z` 一次撤销）；光标不在行尾时恢复常规右移 / 行尾 / 按词右移。 |
| `Tab` / `Enter` | 有选中项时默认均只**确认填入**不执行（无候选选中时 `Tab` 选首项，单候选直接确认；`TabBehavior = 'Cycle'` 时 `Tab` 循环切换候选）；无选中项时 `Enter` 提交执行，若 `SmartMultilineEnter` 开启且存在未闭合引号/括号/管道符/行尾反引号则自动换行。 |
| `Shift+Tab`（VT：`CSI Z`） | 按显示顺序反向预览，不确认；未选中或在首项时回绕到末项。 |
| `Esc` | 退出历史或撤销预览并恢复原始光标；无预览时依次取消选区 → 关闭面板并隐藏当前幽灵建议 → 清空当前行。 |
| 空行 `↑` / `↓` | 直接在行内逐条回溯历史，不弹面板；`Enter` 一次提交，直接编辑即接管；最旧处停住，越过最新一条回到空行。 |
| `Ctrl+R`；非空单行 `↑` | 打开历史筛选面板，保留查询与光标且不自动选首项（空行按 `Ctrl+R` 仍列出历史）；`↑`/`↓` 预览，左右键接管并退出历史。 |
| `Ctrl+J`（Win32 也可用 `Shift+Enter`） | 插入换行；逻辑续行显示 ` >> `（屏幕软折行不重复显示）。多行时 `↑`/`↓` 优先跨逻辑行移动。 |
| `←` / `→`、`Backspace` / `Delete` | 按完整 Unicode 字素移动和删除（例如 `👍🏽`、`🇨🇳`、`👨‍👩‍👧‍👦` 一次跨越/删除，不留孤立修饰符）。 |
| `Home` / `End`、`Ctrl+A` / `Ctrl+E` | 前两者到当前逻辑行首/尾；后两者（以及 `Ctrl+Home` / `Ctrl+End`）到整段缓冲区首/尾。可在 `KeyMap` 中将任意键位映射到 `SelectAll`（全选）。 |
| `Ctrl+Left/Right`、`Ctrl+Backspace` / `Alt+Backspace` / `Ctrl+Delete`、`Ctrl+W/U/K` | 按词移动、前后删词、删到行首 / 行尾。 |
| `Shift+方向` / `Shift+Home/End`、`Ctrl+C/X/V` | 扩展选区；有选区时 `Ctrl+C` 复制、`Ctrl+X` 剪切，无选区时 `Ctrl+C` 取消当前行；`Ctrl+V` 读取系统剪贴板一次性粘贴（不执行）。 |
| `Ctrl+L` | 清空当前视口上方输出并将原彩色提示符、草稿与面板重绘到屏幕顶部（`ClearScreen`，保留终端回卷历史）。 |
| `Ctrl+Z` / `Ctrl+Y` | 撤销 / 重做（连续键入的非空白字符合并为一组，导航不进撤销栈，确认、采纳建议或粘贴为独立一次编辑）。 |
| 空行 `Ctrl+D` | 输入 `exit` 退出当前 `pwsh` 会话。 |

---

## 2. Win32 与 VT 输入模式差异

| 模式 | 说明 |
| :--- | :--- |
| `Win32`（默认） | 保留真实虚拟键码与修饰键。默认忽略 `Alt+Enter` 和返回 CR 的 `Ctrl+Enter`（防止误提交），`Shift+Enter` / `Ctrl+J` / 返回 LF 的 `Ctrl+Enter` 换行；编辑器内 `Ctrl+V` 整段粘贴且可一次撤销。终端自身的粘贴经 ConPTY 会拆为连续键入。 |
| `VT` | 仅在读行期间启用 Bracketed Paste，支持终端快捷键安全粘贴整段多行文本（不按中间回车提交，可一次撤销，单次超过 4 Mi 个 UTF-16 码元整段丢弃）。推荐用 `Ctrl+J` 换行。常见 ConPTY 输入将 `Shift+Enter` 转为普通回车，可能提交草稿；仅当终端发出独立报告（如 `CSI 13;2u`）时它才换行。 |

---

## 3. 配置命令与行为约定

```powershell
Get-PSAutocompleteOption                                # 返回当前会话配置的独立快照
Set-PSAutocompleteOption -Path ./examples/compact.psd1  # 从 .psd1 或 .json 增量加载
Set-PSAutocompleteOption @{ Theme = 'TokyoNight'; MaxRows = 10 }
Set-PSAutocompleteOption -Reset                         # 恢复当前会话默认值
```

- **增量更新与原子校验**：`Set-PSAutocompleteOption` 按顶层字段增量更新；数组、`KeyMap` 和 `Colors` 整体替换，单个字段设为 `$null` 即恢复该字段默认值。未知键、非法颜色/键位/正则或越界数值会**整次拒绝**，保留原配置不变。
- **生效时机**：配置改动仅作用于当前会话，不改写 `$PROFILE`，从下一次读行生效；`AutoLoadNativeCompleters` 与 `NativeCompletion` 对原生兜底的启停立即生效。
- **完整配置示例**：见 [examples/compact.psd1](../examples/compact.psd1)。

---

## 4. 全量配置项

| 选项 | 默认值 | 可选值与作用 |
| :--- | :--- | :--- |
| `InputMode` | `Win32` | `Win32` 或 `VT`（支持终端括号粘贴）。 |
| `KeyMap` | `@{}` | 快捷键 → 动作映射，如 `@{'Ctrl+G'='History'; 'Ctrl+A'='SelectAll'; 'Ctrl+R'='Ignore'}`。支持 `Enter`/`Tab`/`Escape`/`Backspace`/`Delete`、方向键、`Home`/`End`、`PageUp`/`PageDown` 及带 `Ctrl`/`Alt` 的字母（可加 `Shift`）；包含 `SelectAll`、`ClearScreen`、`PageUp`、`PageDown`、`AcceptSuggestion`、`AcceptSuggestionWord` 等动作（完整列表见 [KeyBindings.cs](../src/PSAutocomplete/KeyBindings.cs)）。 |
| `EnterBehaviorWhenSelected` | `Confirm` | `Confirm`（同 `Tab`，只确认）、`ConfirmAndExecute`（确认并提交）、`ExecuteHistoryOnly`（仅对历史项直接执行）。 |
| `TabBehavior` | `Confirm` | `Confirm`（有选中项时 `Tab` 确认填入）或 `Cycle`（`Tab` 按显示顺序循环预览下一项，单候选仍直接确认）。 |
| `SmartMultilineEnter` | `$true` | 无选中项按 `Enter` 时检测 PowerShell AST 的 `IncompleteInput`（如未闭合引号/括号/管道符/行尾反引号），自动插入换行续行而非报错提交。 |
| `InlinePrediction` | `History` | `History`（行尾以暗色显示最新单行历史匹配，`→`/`End` 整行采纳、`Ctrl+Right`/`Alt+F` 逐词采纳）或 `None`（关闭）。 |
| `AutoAppendSpace` | `$false` | 开启后，确认命令名、子命令、非 `=`/`:`/路径结尾的选项时自动补一个尾随空格并立即触发下一级补全（已有空格则右移跳过，不重复追加；目录、历史项与直接执行不追加）。 |
| `LiveInsertOnNavigate` | `$true` | 关闭后方向键只高亮候选，确认时才替换到命令行。 |
| `AutoAppendDirectorySeparator` | `$true` | 目录补全自动补 `\` 并继续展开下级；带引号目录会将 `\` 和光标放在闭引号内。 |
| `LayoutMode` | `SinglePaneSwitch` | `SinglePaneSwitch`（单区切换）或 `StackedSections`（上方简短历史 + 下方补全，焦点区已有的整行历史不在只读区重复展示）。 |
| `MaxRows` / `MaxColumns` / `MaxColumnWidth` | `8` / `6` / `36` | 正文行上限 `1..40`、列上限 `1..16`、单列内容宽 `8..120`（受终端尺寸约束）。混合网格按常规补全定列宽，过长历史标签自动左缩略共同前缀（`…` / ASCII `<`）。 |
| `ShowPanelHeaders` / `ShowHints` / `ShowTooltips` | `$true` / `$true` / `$true` | 分别控制整行面板标题（关闭不占空行）、标题内快捷键提示、底部选中项详情栏。 |
| `Theme` / `GlyphMode` / `Colors` | `CatppuccinMocha` / `Unicode` / `@{}` | 主题：`CatppuccinMocha`、`TokyoNight`、`Terminal16`；符号：`Unicode`、`Ascii`、`NerdFont`；`Colors` 可用 `#RRGGBB` 覆盖任意颜色角色（角色表见 [Palette.cs](../src/PSAutocomplete/Palette.cs)）。不会更改终端主题。 |
| `SpecCompletion` / `HistoryCompletion` / `NativeCompletion` | 全 `$true` | 三个补全源总开关。`HistoryCompletion` 仅控制补全网格中的历史快候选，不影响 `Ctrl+R`、`↑` 回溯或落盘；关闭 `NativeCompletion` 同时关闭宿主路径与动态补全。 |
| `BuiltInSpecs` | `@('git','agy')` | 启用的内置 Spec 子集，可传 `@()`，不影响会话自定义的 Spec。 |
| `AutoLoadNativeCompleters` | `$false` | 在 `NativeCompletion` 开启时，按需为当前会话启用常用原生 CLI 补全适配器（详见 [补全与扩展指南](COMPLETION.md)）。 |
| `HistoryMode` / `HistoryPath` / `InheritPSReadLineHistory` | `File` / `%LOCALAPPDATA%\PSAutocomplete\history.jsonl` / `$true` | `HistoryMode`：`File`、`MemoryOnly`、`Disabled`。默认使用内置 `HistoryPath` 且 `InheritPSReadLineHistory = $true` 时，以只读方式先加载 PSReadLine 历史（`%APPDATA%\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt`，支持反引号多行续行并经 `SkipCommands` 过滤），再叠加本模块 JSONL 历史，绝不修改 PSReadLine 原文件。自定义 `HistoryPath` 必须为绝对 `.jsonl` 路径；切换模式或路径隔离历史，不将内存记录写回磁盘。 |
| `SkipCommands` / `MemoryOnlyCommands` | `@()` / `@()` | 不区分大小写的非回溯正则数组，对完整命令匹配。前者跳过记录与落盘，后者仅留本会话内存；跳过优先，匹配超时按跳过处理。默认未内置敏感命令规则。 |
| `MaxHistory` / `HistoryDuplicates` / `HistoryMatch` | `5000` / `Consecutive` / `PrefixAndSubstring` | 内存容量 `1..100000`（不截断磁盘文件）。去重：`Consecutive`、`All`、`None`（按完整原文区分大小写识别）。匹配（不区分大小写）：`PrefixAndSubstring`、`Prefix`、`Fuzzy`。 |
