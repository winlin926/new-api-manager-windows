# New API 管理器（Windows）

<img src="Assets/new-api-manager-icon.png" width="96" alt="New API 管理器图标">

`New API 管理器`是一个 Windows 本地桌面工具，用来管理你**已经单独安装好的** [New API](https://github.com/QuantumNous/new-api) 服务。它不是 New API 本体，也不替代上游项目；它把日常需要在终端里完成的启动、查看状态、打开网页、停止服务和检查更新，集中到一个 WPF 窗口中。

如果你的电脑上已经有包含 `new-api.exe` 的目录，希望把它作为本地服务长期运行，这个项目就是为这类场景准备的。

![New API 管理器主界面，展示服务状态、版本更新和最近活动](Assets/new-api-manager-main-window-v1.1.0.png)

> 非官方关联项目。本仓库与 New API 上游项目没有隶属、授权或支持关系；`MIT` 只覆盖这里的管理器原创源码，New API 仍按照上游的 `AGPL-3.0` 许可证单独分发。

## 它解决什么问题

New API 在 Windows 上可以直接运行，但日常维护通常仍要记住服务目录、端口、启动命令、浏览器地址和更新步骤。这个管理器围绕一个本地 `new-api.exe` 实例提供固定的操作入口：

- **启动服务**：从你选定的 New API 安装目录启动 `new-api.exe`。
- **查看状态**：检查服务是否已在设定端口正常响应。
- **打开管理网页**：服务可用后直接打开本机网页，不需要手动拼地址。
- **安全停止**：只处理路径与当前配置完全一致的服务进程，避免误结束其他程序。
- **检查并安装更新**：从 New API 官方 Release 获取 Windows x64 更新，完成校验后再替换本地程序。
- **守护模式**（默认开启，可在设置中关闭）：管理器运行期间每 5 秒检测服务状态，发现服务进程意外退出时自动拉起并记录活动；主动停止和更新期间不会触发。管理器关闭后没有任何后台行为。
- **系统托盘**（默认关闭，可在设置中开启）：开启后点关闭窗口会隐藏到托盘而不是退出，左键单击或双击托盘图标恢复窗口，右键菜单可直接启动/停止服务、打开网页或真正退出。

## 适合的使用场景

### 在个人 Windows 电脑上运行 New API

你已经下载并配置好了 New API，只是不想每次开终端、切目录再执行程序。打开管理器后，选择一次 `new-api.exe` 所在目录，之后可从桌面窗口启动服务并打开 `http://localhost:端口/`。

### 把 New API 当作日常本地服务维护

服务需要经常启动、确认是否还活着，或在使用完后正常停止。管理器会用 `127.0.0.1` 做内部健康检查，同时使用 `localhost` 打开浏览器页面，避免把本地访问流程分散到多个命令里。

### 希望更新时有明确的保护措施

更新不是直接覆盖文件：管理器先读取 New API 官方 Release 的 Windows x64 资产和 SHA-256 校验清单，校验通过后才替换。它只备份和处理 `new-api.exe` 及版本标记；数据库、日志、密钥和账户信息不属于更新范围。替换、启动或健康检查失败时，会恢复旧二进制和版本标记。

## 日常使用

1. 先按 [New API 官方说明](https://github.com/QuantumNous/new-api) 单独安装并配置服务，确保目录中存在 `new-api.exe`。
2. 构建或运行本管理器。第一次找不到同目录的 `new-api.exe` 时，会自动打开设置窗口。
3. 选择**包含 `new-api.exe` 的目录**，确认服务端口。默认端口是 `3000`；网络受限时可选择填写仅供检查官方 Release 使用的代理地址。「行为选项」里可以选择开启系统托盘常驻，以及是否在服务意外退出时自动拉起（默认开启）。
4. 在主窗口启动服务，确认状态后点击打开网页；需要结束服务时使用停止按钮，需要升级时先检查更新再执行更新。

管理器的设置仅保存在当前 Windows 用户的 `%LOCALAPPDATA%\NewApiManager\settings.json`，不会写入系统环境变量或修改 New API 的数据库配置。

## 使用边界

这个仓库只提供管理器源码，不包含以下内容：

- New API 上游源码或 `new-api.exe` 二进制。
- Windows 管理器 EXE、PDB、发布包或安装器。
- 数据库、日志、截图、本机配置、API Key、账号信息或环境文件。

它面向 Windows x64 的本地 `new-api.exe` 服务，不管理 Docker、远程服务器或其他来源的同名进程。端口由外部程序占用、进程路径无法确认或出现多个匹配进程时，停止和更新操作会拒绝继续。

## 从源码构建

需要 Windows x64 和 .NET 10 SDK，并确保 `dotnet` 可从 `PATH` 调用。在仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1
```

默认发布到 `publish`。可指定输出目录，或显式复制到部署目录：

```powershell
pwsh -NoProfile -File .\build.ps1 -OutputPath D:\package\new-api-manager
pwsh -NoProfile -File .\build.ps1 -DeploymentDirectory D:\NewAPI
```

构建脚本不包含个人目录、固定代理或固定部署路径；若 SDK 不在 `PATH`，可传入 `-Dotnet C:\path\to\dotnet.exe`。

## 验证

```powershell
pwsh -NoProfile -File .\verify.ps1
```

验证程序覆盖设置处理、受管进程的精确路径识别、外部进程拒绝、校验和失败、更新失败回滚，以及数据库文件不被更新事务修改。

## 项目关系与许可证

- 上游服务：[`QuantumNous/new-api`](https://github.com/QuantumNous/new-api)
- 上游许可证：[`AGPL-3.0`](https://github.com/QuantumNous/new-api/blob/main/LICENSE)
- 本管理器许可证：[MIT](LICENSE)

使用 New API 前，请自行阅读并遵守上游项目的安装说明、许可证和适用法律。
