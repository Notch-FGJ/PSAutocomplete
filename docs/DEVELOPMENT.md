# 开发、架构与测试指南

本文档面向参与开发、调试和发版的贡献者，涵盖架构设计、源码布局、沙盒演示、自动化测试套件、性能基准及人工验收清单。最终用户安装与配置说明见根目录 [README.md](../README.md)。

---

## 1. 架构概览

### 输入线程与宿主线程协作

模块的 `EditorSession.ReadLine()` 在独立后台线程中处理 Win32/VT 输入事件与终端渲染，宿主线程停留在当前 PowerShell Runspace 中串行执行原生补全，从而安全访问当前会话的变量、Provider 位置和已注册的 `Register-ArgumentCompleter`。

```text
常规使用: Import-Module PSAutocomplete -> PSConsoleHostReadLine -> EditorSession -> Reader
独立演示: Start-Poc.ps1 -> pwsh -NoProfile -> Host.ps1 -> 同一模块 (+ 演示提示符 + CLI 按需加载)

输入 / 绘制线程                               宿主线程 (当前 Runspace)
ReadConsoleInputW -> 编辑 -> Spec/内存历史     等待请求，仅保留一个待处理槽位
当前版本快候选立即可选  -- 文本、光标、Revision -> CommandCompletion.CompleteInput / 路径提供者
菜单预览保持不动        <- 同版本原生结果按项合并 --
WriteConsoleW (VT 同步帧)
```

关键调度不变量：
- **Latest-Wins 只覆盖尚未开始的请求**：[CompletionEngine](../src/PSAutocomplete/CompletionEngine.cs) 在宿主被唤醒后留出 18 ms 合并窗口，连续敲键自然合并，但不强制抢占正在执行中的第三方补全器。
- **版本与在途复用**：[LineEditor](../src/PSAutocomplete/LineEditor.cs) 每次文本/光标编辑递增 `_revision` 并使旧网格退化为只读显示，一批 OS 事件仅向宿主发最后一次请求；若当前版本结果尚在路上，按 `↓` / `Tab` / `Shift+Tab` 仅记录到达后的选取方向并复用同一次在途请求。
- **退出回收与宿主保护**：提交或取消时先请求停止活动管道并等待 Runspace 归还，同时在 `finally` 中精确恢复 `global:LASTEXITCODE`（含变量原本不存在或为 `$null` 的情况）。
- **调用者作用域隔离**：[EditorSession](../src/PSAutocomplete/EditorSession.cs) 通过 `CallerHook` 构造不绑定模块 SessionState 的 AST ScriptBlock，确保原生补全和适配器解析命令时始终遵循调用者作用域的局部别名与函数优先级。

---

## 2. 目录结构

```text
PSAutocomplete/
├── .github/workflows/windows.yml  # Windows CI 验证与版本标签自动发布
├── README.md                      # 面向最终用户的项目首页与快速开始
├── CHANGELOG.md                   # 版本变更记录
├── LICENSE                        # MIT 许可证
├── install.ps1                    # 一键下载、校验 SHA-256 并安装到 PSModulePath 的脚本
├── Start-Poc.ps1                  # 变更检测 -> dotnet build -> 启动无 profile 沙盒 pwsh
├── Host.ps1                       # 仅在沙盒演示中设置 UTF-8、演示提示符和按需 CLI 适配器
├── docs/
│   ├── CONFIGURATION.md           # 完整快捷键、Win32/VT 输入差异与全量配置参考
│   ├── COMPLETION.md              # 两阶段补全机制、CLI Spec v1 契约与 36 个原生适配器说明
│   ├── DEVELOPMENT.md             # 本文档：架构、构建、测试与发布说明
│   └── assets/completion-grid.gif # README 演示动画
├── scripts/
│   ├── Pack-Module.ps1            # 打包与校验 Release ZIP 和 .sha256
│   └── New-ReleaseNotes.ps1       # 从 CHANGELOG.md 提取版本说明并生成 GitHub Release Notes
├── examples/
│   ├── compact.psd1               # 可直接加载的会话配置示例
│   └── teamctl.json               # 声明式 CLI Spec JSON v1 示例
├── module/
│   ├── PSAutocomplete.psd1        # 模块清单（版本、元数据、导出命令）
│   ├── PSAutocomplete.psm1        # 模块入口、读行钩子接管/恢复、Cmdlet 封装
│   ├── NativeAdapters.json        # 按需原生 CLI 适配清单（含上游生成参数与来源）
│   └── NativeAdapterWorker.ps1    # 独立无 profile pwsh 子进程 Worker
├── src/PSAutocomplete/
│   ├── PSAutocomplete.csproj      # net10.0 类库；编译后自动打包到 bin/<Config>/PSAutocomplete/
│   ├── Reader.cs                  # 双线程编排、输入批读、退出回收、RunCompletionProbes 诊断入口
│   ├── EditorSession.cs           # 会话级配置快照、CallerHook、历史与 Spec 生命周期
│   ├── KeyBindings.cs / Palette.cs # Win32/VT 共用键位映射与主题配色表
│   ├── LineEditor.cs              # 编辑器状态机：编辑、导航、预览、确认与版本校验
│   ├── FastCompletion.cs / SpecCompletion.cs  # 输入线程快层：内存历史与 AST 字面 CLI 补全
│   ├── SpecRegistry.cs / Specs/   # Spec 注册表与内嵌 git.json / agy.json
│   ├── CompletionSnapshot.cs      # 逐项替换范围、引号目录续补、按实际编辑去重合并
│   ├── CompletionEngine.cs        # Latest-Wins 队列、宿主原生补全与路径过滤/补全
│   ├── NativeAdapterSession.cs    # -NativeFallback 所有权管理、字面输入校验与子进程调度
│   ├── ConsoleInterop.cs          # Win32 ConsoleMode、WriteConsoleW、ReadConsoleOutputW、批读边界
│   ├── TerminalRenderer.cs        # VT 同步输出、Resize 锚点跟踪、单区/叠放布局、底栏详情
│   ├── CompletionGridView.cs      # 混合网格定宽、长历史共同前缀缩略、只读区历史去重
│   ├── MenuState.cs               # 面板状态机 (Hidden / CompletionGrid / HistoryList) 与滚动
│   ├── SyntaxHighlighter.cs       # 无 Runspace 依赖的 Parser.ParseInput 实时语法高亮
│   ├── LineBuffer.cs              # 多行文本缓冲、完整 Unicode 字素导航/删除/选区与按词编辑
│   ├── EditJournal.cs             # 有界撤销/重做栈（100 步 / 1 Mi 字符上限）
│   ├── InputLayout.cs             # UTF-16 偏移与物理行列映射、续行提示符、选区反显
│   ├── WindowsClipboard.cs        # 显式快捷键触发的 Win32 Unicode 剪贴板读写
│   ├── VtInputDecoder.cs          # 可选 VT 键盘、BackTab 与 Bracketed Paste 解码
│   ├── TextWidth.cs               # 列宽计算、SGR 剥离、单行化与截断对齐
│   └── HistoryStore.cs            # LinkedList + Dictionary 索引的独立 JSONL 历史存储
└── tests/
    ├── PSAutocomplete.Tests.csproj
    ├── Phase1A.cs / Phase1B.cs / Phase2.cs / Phase3.cs  # 状态机、布局、历史与补全回放测试
    ├── Test-Phase1A.ps1           # 构建并运行全部 C# 回放测试 + 宿主原生探针与取消测试
    ├── Test-Module.ps1            # 独立进程：模块启停/卸载、PSReadLine 恢复、配置与 Spec 校验
    ├── Test-NativeAdapters.ps1    # 实装 CLI、作用域优先级、正则字面量、缓存/超时/进程树回收
    └── ConPtySmoke.py             # 独立 Windows ConPTY 端到端测试（Win32/VT/Resize/延迟）
```

---

## 3. 沙盒演示与诊断探针

在仓库根目录可直接启动不污染日常 `$PROFILE` 的隔离演示会话：

```powershell
.\Start-Poc.ps1           # 检测到源码/模块变更时自动 Release 构建，随后启动独立 pwsh
.\Start-Poc.ps1 -Rebuild  # 强制重编并启动
.\Start-Poc.ps1 -VtInput  # 以 VT 输入模式（Bracketed Paste）启动
```

`Host.ps1` 仅在该演示会话中设置 UTF-8、Catppuccin 提示符并开启 `AutoLoadNativeCompleters = $true`。

需要单独测量当前会话的原生补全匹配数和耗时（不含键盘与渲染）时，可运行内置诊断探针：

```powershell
[PSAutocomplete.Reader]::RunCompletionProbes(@('Get-Ch', 'uv run --a', 'fd --ex', 'rg --co', 'dotnet bu'))
```

---

## 4. 自动化测试

所有脚本均在仓库根目录运行。测试使用临时历史文件与内存剪贴板替身，不改动用户日常历史或系统剪贴板。

```powershell
# 1. 构建并运行全部 C# 状态机回放 + 原生补全探针 + 退出码与取消恢复测试
.\tests\Test-Phase1A.ps1

# 2. 独立进程：模块按名导入、启停/卸载、PSReadLine 恢复、配置原子校验与 Runspace 隔离
.\tests\Test-Module.ps1

# 3. 独立进程：按需原生适配器（首用、实装 CLI、局部别名/函数优先级、正则、超时与进程树回收）
.\tests\Test-NativeAdapters.ps1

# 4. 独立 Windows ConPTY 端到端测试（需先完成 Release 构建；使用 uv 临时拉取 pywinpty）
uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py

# 可选：仅运行 4 组连续拖窗缩放测试
uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py --resize-only

# 可选：传入本机可信 carapace.exe 路径，在一次性子进程验证真实 git 桥（不下载/安装）
uv run --no-project --with pywinpty python .\tests\ConPtySmoke.py --carapace C:\path\to\carapace.exe
```

### 已验证环境与两阶段实测

| 验证环境 | 覆盖范围 |
| :--- | :--- |
| Windows / PowerShell 7.6.7（.NET 10.0.13）及 Microsoft Store 版 7.7.0（.NET 11.0.0） | Release 零警告构建、全套 C# 状态机回放、模块生命周期、10 个实装 CLI 适配器（`docker`、`dotnet`、`fd`、`gh`、`kubectl`、`rg`、`rustup`、`starship`、`uv`、`winget`）、退出码与取消回收。 |
| 独立 Windows ConPTY（固定输入驱动） | Win32：CP936 下中文与 emoji、跨提示符输入、取消、修饰键、全字素编辑和多行编辑。VT：括号粘贴、撤销/重做、多行历史回放、尾随输入归还宿主。连续 120→8 列拖窗编辑与回宽。真实 carapace 1.8.5 git 桥共存与尾空格保留。 |

两阶段延迟实测（Release 产物，Windows ConPTY 下输入 `git sta`，丢弃 1 次预热后各取 5 次中位数，单位 ms）：

| 原生提供者 | 快层计算 | 本次编辑 → 首个可选网格写入终端 | 同一编辑 → 原生结果到达 |
| :--- | ---: | ---: | ---: |
| 普通 | 0.088 | 0.192 | 23.945 |
| 人为增加 180 ms | 0.055 | 0.145 | 212.594 |

两个耗时以输入线程创建该 revision 为共同起点；首帧在实际写出当前版本可选候选行后打点，不含键盘传输和终端上屏耗时。

---

## 5. 人工终端验收清单

自动化测试之外，真实输入法、系统剪贴板和各终端（Windows Terminal / WezTerm / Alacritty）的显示手感通过以下清单人工抽检：

1. **历史筛选与空行回溯**：依次执行 `Write-Output hello`、`Write-Output hello2`、`Write-Output hello23`。输入 `Write-Output hello` 按 `Ctrl+R` 确认行内不变且无高亮；补 `2` 后按 `↓` 预览再 `Esc` 回到 `hello2`；另选中 `hello23` 后输入 `X` 再 `Esc` 应保留 `hello23X`；空行 `↑`/`↑`/`↓`/`↓` 仅行内回溯且最后回到空行；在 `Ctrl+R` 面板删空字符应收起面板。
2. **多行与真实剪贴板**：默认模式输入 `Write-Output one`，`Shift+Enter` 后输入 `Write-Output two`。用 `Shift+方向` 选中字符试 `Ctrl+C`/`Ctrl+V`、`Ctrl+Z`/`Ctrl+Y`，最终 `Enter` 一次提交。
3. **VT 括号粘贴**：`.\Start-Poc.ps1 -VtInput` 下用终端快捷键粘入两行命令，按 `Enter` 前不应执行，`Ctrl+Z`/`Ctrl+Y` 可整段撤销恢复；执行后 `Ctrl+R` 应仅见一条多行记录。
4. **模块接管与配置**：在日常 `pwsh` 中导入模块确认提示符不变，加载 `examples/compact.psd1` 验证 `StackedSections` + `TokyoNight` + `Ctrl+G` 历史切换，再执行 `Set-PSAutocompleteOption -Reset` 和 `Disable-PSAutocomplete` 恢复原读行。
5. **两阶段慢合并与自定义 Spec**：注册延迟 1 秒的 `git` 补全器，输入 `git sta` 立即 `↓` 预览 `git status`，确认原生结果晚到时不跳选且 `Esc` 回到 `git sta`。注册 `examples/teamctl.json`，输入 `teamctl build --profile r` 选中 `release candidate`，确认 `Tab` 填入带引号字面量且不执行。

---

## 6. 打包与发布检查

1. 保持版本号同步：
   - `module/PSAutocomplete.psd1` 中的 `ModuleVersion` 与 `PrivateData.PSData.ReleaseNotes`
   - `src/PSAutocomplete/PSAutocomplete.csproj` 中的 `<Version>`
   - `CHANGELOG.md` 对应版本条目
2. 清理并构建 Release 产物：
   ```powershell
   dotnet build ./src/PSAutocomplete/PSAutocomplete.csproj -c Release
   Test-ModuleManifest -Path ./bin/Release/PSAutocomplete/PSAutocomplete.psd1
   ```
3. 核对 `bin/Release/PSAutocomplete/` 发布目录仅包含运行时必需的 5 个文件：
   - `PSAutocomplete.psd1`
   - `PSAutocomplete.psm1`
   - `PSAutocomplete.dll`
   - `NativeAdapters.json`
   - `NativeAdapterWorker.ps1`
4. 本地打包：测试通过后运行 `./scripts/Pack-Module.ps1 -SourceRoot . -OutputDirectory ./dist -ExpectedVersion 0.1.0`（换成实际版本，使用空输出目录）。ZIP 包含一个 `PSAutocomplete/` 目录、上述 5 个文件及完整 MIT 许可证；脚本逐文件校验并输出 `.sha256`。
5. [Windows CI and release](../.github/workflows/windows.yml) 在 PR 和 `main` 推送时构建、跑回放/模块/适配器与 Win32/VT ConPTY 测试并保存 ZIP，不发布。推送 `x.y.z` 标签时，通过相同检查后自动创建 GitHub Release。已有标签可从 `main` 手动补发：`gh workflow run windows.yml --ref main -f tag=0.1.0`。打包目标始终是该标签的提交，不移动标签、不覆盖已发布版本。
