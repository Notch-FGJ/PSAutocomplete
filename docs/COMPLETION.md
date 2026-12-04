# 补全机制、CLI Spec 与原生适配器指南

本文档说明 PSAutocomplete 的两阶段补全机制、自定义声明式 CLI Spec（JSON v1）契约，以及按需加载的 36 个原生 CLI 补全适配器。快速上手见根目录 [README.md](../README.md)。

---

## 1. 两阶段实时补全

每次输入批次结束时：

1. **快层（输入线程，亚毫秒级）**：先查已启用的声明式 CLI Spec，再查最近 512 条会话内存历史（最多返回 6 条更长的前缀命中）。有命中即可直接预览和选择，不等待宿主。
2. **原生层（宿主线程，当前 Runspace）**：运行 `CommandCompletion.CompleteInput`（18 ms 合并窗口、Latest-Wins）。仅当版本、文本和光标完全一致时合并到快层之后，按实际文本/光标编辑去重，保留原生提供者有意附带的尾空格。与 [carapace](https://carapace-sh.github.io/carapace-bin/setup.html#powershell) 等带颜色的补全桥共用时，列表和详情自动剥离第三方 SGR 配色并保留原插入文本。

---

## 2. 声明式 CLI Spec（JSON v1）

模块内置精选的 [git](../src/PSAutocomplete/Specs/git.json) 与 [agy](../src/PSAutocomplete/Specs/agy.json) 定义，支持按会话动态注册自定义 JSON Spec（完整示例见 [examples/teamctl.json](../examples/teamctl.json)）：

```powershell
Get-PSAutocompleteSpec
Set-PSAutocompleteOption @{ BuiltInSpecs = @('git') }
Register-PSAutocompleteSpec -Path ./examples/teamctl.json
# 也支持直接传入哈希表，重名加 -Force 覆盖当前会话定义
Register-PSAutocompleteSpec -Spec @{ version = 1; name = 'mycli'; options = @(@{ name = '--help' }) }
Unregister-PSAutocompleteSpec teamctl
```

### JSON v1 字段契约

| 字段 | 说明 |
| :--- | :--- |
| `version`、`name`、`description` | 根对象必须含 `"version": 1` 与命令名；`description` 可选，展示为底部详情。 |
| `subcommands`、`options` | 递归子命令与本节点选项数组；选项名区分大小写（如 `-C` 与 `-c`）。 |
| 选项 `choices` / `value` | 二选一。`choices` 为静态枚举数组（按 PowerShell 字面量安全引用）；`value` 可为 `text` / `path` / `native`；均省略表示开关；名称以 `=` 结尾表示附着值形式（如 `--config=`）。 |
| 节点 `argument` / `showPathsOnEmpty` | `argument` 可为 `path` 或 `native`。`showPathsOnEmpty`（默认 `true`，仅 `argument: "path"` 可设为 `false`）在未输入首个位置参数前先展示选项并隐藏无关文件项（如内置 `git status`）。 |

- 单个 Spec 文件大小上限为磁盘 1 MiB / 256 Ki UTF-16 码元。
- Spec 不接受脚本字段；复杂表达式、变量、重定向、`--%` 及动态补全自动交由原生引擎处理。

---

## 3. 按需加载原生 CLI 补全适配器

正式模块默认不接管 `-NativeFallback`。需要为当前会话按需补齐常用外部 CLI 时可显式开启：

```powershell
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $true }
Get-PSAutocompleteNativeAdapter | Format-Table Name, Kind, State, Generator
Set-PSAutocompleteOption @{ AutoLoadNativeCompleters = $false }
```

### 支持清单（36 个 CLI）

清单 [module/NativeAdapters.json](../module/NativeAdapters.json) 目前收录 36 个官方支持 PowerShell 补全或标准查询协议的 CLI：

| 类别 | 命令 |
| :--- | :--- |
| 开发、构建与包管理 | `uv`、`ruff`、`ty`、`pixi`、`air`、`dotnet`、`winget`、`rustup`、`deno`、`just`、`task`、`mise` |
| 容器与 Kubernetes | `docker`、`podman`、`kubectl`、`helm`、`minikube`、`kind`、`k3d`、`k9s`、`flux`、`argocd` |
| 托管、发布与站点 | `gh`、`glab`、`goreleaser`、`nfpm`、`hugo` |
| 终端、文件与配置 | `rg`、`fd`、`bat`、`starship`、`rclone`、`restic`、`chezmoi`、`yq`、`op` |

### 隔离与安全设计

- **懒加载与作用域安全**：开启或列表时不扫描 `PATH`、不启动任何工具。仅在文件系统目录为清单中的裸命令或 `name.exe` 补参数时按调用者作用域解析，已有专属补全器、局部别名、函数优先；只执行解析出的同名 `.exe`。
- **隔离执行**：生成的补全脚本仅在独立的无 profile `pwsh` 子进程中加载并复用；Cobra / `dotnet` / `winget` / `just` 使用各自官方参数协议查询，不将编辑文本当作脚本执行。固定参数协议按字面值传递正则、模板等参数；对于不透明脚本，遇到这类特殊字符时只查询可识别的静态候选表，否则不提供候选。
- **所有权与状态诊断**：若会话中已有其他 `-NativeFallback` 所有者，开启会原子报错且不覆盖对方；状态可在 `Get-PSAutocompleteNativeAdapter` 中查看（`NotLoaded` / `Loaded` / `Missing` / `Failed` / `TimedOut` / `QueryFailed`）。宿主环境变量变化时自动重建缓存；升级工具后可通过关闭再开启 `AutoLoadNativeCompleters` 清空缓存。仅在信任 `PATH` 上已安装 CLI 时启用。
