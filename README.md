# New API 管理器（Windows）

<p>
  <img src="Assets/new-api-manager-icon.png" width="84" alt="New API 管理器图标">
</p>

一个面向 Windows 10 / 11 的本地桌面管理工具，用来维护你**已经单独安装好的** [New API](https://github.com/QuantumNous/new-api)（`new-api.exe`）服务。

它不是 New API 本体，也不替代上游项目；只把日常需要在终端里反复执行的启动、停止、重启、健康检查、查看日志、打开管理网页以及官方版本升级，收敛进一个干净、克制的原生单文件桌面窗口里。

![New API 管理器主界面](Assets/new-api-manager-main-window-v2.0.0.png)

> **非官方关联说明**：本仓库与 New API 上游项目无隶属、授权或官方支持关系。仓库内的 [MIT 许可证](LICENSE) 仅覆盖本管理器的原创源码；New API 本体仍由上游按 [`AGPL-3.0`](https://github.com/QuantumNous/new-api/blob/main/LICENSE) 独立分发。

---

## 功能特性

- **安全启停与一键重启**
  - 启动前检查端口占用与同名进程；停止、重启和更新时**严格校验进程完整路径**，只操作当前配置目录下的唯一 `new-api.exe` 实例，绝不误杀外部同名进程。
  - 服务运行期间每 5 秒通过 `127.0.0.1` 静默执行 HTTP 健康检查，实时显示进程 `PID`、运行时长与内存占用。
- **守护与自动化**
  - **崩溃自动重启**（默认开启）：管理器运行期间若检测到受管服务意外退出，自动重新拉起并记录动态；主动停止与更新期间不会误触发。
  - **自动运行与开机自启**：支持打开管理器时自动启动服务，支持写入当前用户 Windows 启动项（无需管理员权限），并可配合 `--minimized` 参数开机静默驻留系统托盘。
- **官方版本更新与自动回滚**
  - 直接通过 `QuantumNous/new-api` 官方 Release 页面与 `checksums-windows.txt` 校验清单获取 Windows x64 版本（不依赖易受限流的匿名 GitHub REST API），支持断点续传并实时显示下载进度与速率。
  - 下载文件通过 **SHA-256** 校验后才会停服替换；替换前自动备份旧版 `new-api.exe`、版本标记以及本地 SQLite 数据库（`one-api.db` 及 `-wal` / `-shm` / `-journal`）。
  - 若新版本启动失败或未通过健康检查，自动还原旧版程序与数据库；若失败的新版本已改动数据库文件，会额外保留 `.migrated.db` 副本以便人工恢复。
  - 内置历史备份列表与一键清理（保留最近 2 份常规备份，始终保护含迁移快照的恢复备份）。
- **内置日志查看**
  - 采用共享读写模式（`FileShare.ReadWrite`）无锁读取日志尾部，支持切换查看 **New API 服务日志**（可在设置中开启自动传入 `--log-dir logs`）与 **管理器日志**，提供关键字过滤、复制与一键打开目录。
- **轻量原生桌面体验**
  - 基于 **.NET 10 WPF** 构建，**零第三方 NuGet 依赖**，发布产物仅单个 `NewApiManager.exe`。
  - 支持 **跟随系统 / 浅色 / 深色** 外观实时切换、Windows 11 原生圆角与 `PerMonitorV2` 高分屏缩放；支持最小化到系统托盘及深浅色托盘快捷菜单，重复双击程序时自动唤醒已运行窗口。

---

## 快速使用

1. 先按 [New API 官方文档](https://github.com/QuantumNous/new-api) 下载并配置好 Windows 版服务，确保目录内存在 `new-api.exe`。
2. 运行 `NewApiManager.exe`（可放在任意位置，也可直接放到 `new-api.exe` 同级目录）。首次未检测到同目录的 `new-api.exe` 时，会自动进入 **设置** 页。
3. 在 **设置** 页选择包含 `new-api.exe` 的安装目录、确认服务端口（默认 `3000`），按需填写仅供拉取 GitHub Release 使用的 HTTP/HTTPS 代理，并开启所需的自动化或托盘选项。
4. 回到 **概览** 页点击 **启动服务**，健康检查通过后点击 **打开网页** 即可访问 `http://localhost:端口/`。

---

## 本地文件与数据位置

管理器不会修改系统环境变量，也不会读取、分析或上传你的 API Key、账户信息与业务数据。相关文件位置如下：

| 用途 | 路径 |
| :--- | :--- |
| 管理器配置文件 | `%LOCALAPPDATA%\NewApiManager\settings.json` |
| 管理器运行日志 | `%LOCALAPPDATA%\NewApiManager\new-api-manager.log`（超 1 MB 自动轮转） |
| 官方版本信息缓存 | `%LOCALAPPDATA%\NewApiManager\official-release.json` |
| 服务运行日志（开启后） | `<New API 安装目录>\logs\*.log` |
| 版本标记与更新备份 | `<New API 安装目录>\new-api.version`、`<New API 安装目录>\versions\new-api-manager-backups\` |

---

## 从源码构建

环境要求：Windows 10 / 11 x64，已安装 **.NET 10 SDK** 且 `dotnet` 在 `PATH` 中可用。

在仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1
```

默认会在 `publish\NewApiManager.exe` 生成**自包含单文件可执行程序**（无需目标机器额外安装 .NET 运行时，无多余 DLL 或语言包目录）。

可选参数：

```powershell
# 指定发布输出目录
pwsh -NoProfile -File .\build.ps1 -OutputPath D:\package

# 构建完成后直接将 NewApiManager.exe 复制到你的 New API 目录
pwsh -NoProfile -File .\build.ps1 -DeploymentDirectory D:\NewAPI

# 若 dotnet 不在 PATH 中，可显式指定 SDK 路径
pwsh -NoProfile -File .\build.ps1 -Dotnet "C:\Program Files\dotnet\dotnet.exe"
```

---

## 自动化验证

修改代码或提交前可运行内置验证集：

```powershell
pwsh -NoProfile -File .\verify.ps1
```

共包含 **26 项自动化检查**，覆盖配置归一化与原子写入、受管进程精确路径策略、外部端口占用拒绝、官方 Release 重定向白名单与清单 SHA-256 校验、HTTP 断点续传与下载进度统计、更新失败自动回滚与迁移数据库保留、历史备份安全清理、开机自启命令生成、活动日志文件无锁尾读以及守护重启冷却策略。

---

## 目录结构

```text
├── Assets/                  # 应用图标（PNG / 多尺寸 ICO）与界面截图
├── Commands/                # ICommand / 异步命令实现
├── Converters/              # XAML 值转换器
├── Infrastructure/          # 路径、原子配置、单实例唤醒、主题、开机自启、备份与事务工具
├── Models/                  # 状态探测、更新进度、备份与配置数据模型
├── Services/                # 受管进程控制、官方更新下载校验、无锁日志读取服务
├── Themes/                  # 浅色 / 深色设计令牌与自定义 WPF 控件样式
├── ViewModels/              # 主界面状态编排与命令逻辑
├── Views/                   # 概览、日志、更新、设置四个模块化视图
├── tests/                   # 自动化回归与安全边界验证程序
├── build.ps1                # 单文件自包含发布脚本
└── verify.ps1               # 自动化验证入口脚本
```

---

## 使用边界

- 本仓库**仅包含管理器源码**，不包含或分发 `new-api.exe`、上游源码、预编译二进制安装包、数据库、日志、`.env` 或任何密钥配置。
- 仅面向本机单个 `new-api.exe` 进程管理，不管理 Docker 容器、WSL、远程服务器或多实例集群。
- 当配置端口已被其他程序监听、系统中存在无法核实路径的同名进程、或检测到多个匹配的受管进程时，所有破坏性操作（停止、重启、更新）均会安全中止并提示原因。

---

## 许可证

- 上游项目：[`QuantumNous/new-api`](https://github.com/QuantumNous/new-api)（`AGPL-3.0`）
- 本管理器源码：[MIT License](LICENSE)（另见 [NOTICE](NOTICE) 与 [SECURITY.md](SECURITY.md)）
