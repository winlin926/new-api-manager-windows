# New API 管理器（Windows）

<img src="Assets/new-api-manager-icon.png" width="96" alt="New API 管理器图标">

一个面向 Windows x64 的本地 WPF 管理器，用于启动、观察、停止和更新已经单独安装的 [New API](https://github.com/QuantumNous/new-api) 服务。

> 非官方关联项目。本仓库与 New API 上游项目没有隶属、授权或支持关系；`MIT` 只覆盖这里的管理器原创源码，New API 仍按照上游的 `AGPL-3.0` 许可证单独分发。

## 功能

- 启动、状态检查和打开本地网页，浏览器地址固定使用 `localhost`，健康检查固定使用 `127.0.0.1`。
- 首次运行先尝试管理器所在目录；找不到 `new-api.exe` 时自动打开设置窗口。
- 设置保存在 `%LOCALAPPDATA%\NewApiManager\settings.json`，包含 `newApiRoot`、`servicePort`（默认 `3000`）和可选 `proxyUrl`。
- 停止前要求确认，并且只终止唯一一个路径完全匹配当前设置目录 `new-api.exe` 的进程及其子进程。路径无法读取、出现多个匹配进程或端口由外部程序占用时，管理器拒绝危险操作。
- 从 `QuantumNous/new-api` 官方 Release 读取 Windows x64 资产与 `checksums-windows.txt`，验证 SHA-256 后才替换二进制。
- 更新前仅备份 `new-api.exe` 和版本标记；更新失败会恢复旧二进制和版本标记并尝试重启。数据库、日志、密钥和账户信息不会被读取、复制、删除或替换。

## 本仓库不包含

- New API 上游源码或 `new-api.exe` 二进制。
- Windows 管理器 EXE、PDB、发布包或安装器。
- 数据库、日志、截图、本机配置、API Key、账号信息或环境文件。

首次提交仅发布可复现的源码。需要分发构建产物时，应通过 GitHub Release 单独发布。

## 安装条件

- Windows x64。
- 已单独从 [New API 官方仓库](https://github.com/QuantumNous/new-api) 安装的 `new-api.exe`。
- 从源码构建时需要 .NET 10 SDK，且 `dotnet` 可从 `PATH` 调用。

## 首次配置

1. 构建或启动管理器。
2. 首次找不到同目录的 `new-api.exe` 时，点击自动弹出的“设置”窗口中的“选择目录”。
3. 选择**包含 `new-api.exe` 的目录**，确认服务端口，必要时填写仅供管理器访问 GitHub Release 使用的 HTTP/HTTPS 代理。
4. 保存后，管理器只会把这些设置写入当前用户的 `%LOCALAPPDATA%\NewApiManager\settings.json`。

示例设置文件：

```json
{
  "newApiRoot": "D:\\NewAPI",
  "servicePort": 3000,
  "proxyUrl": null
}
```

不要把数据库路径、密钥、Cookie、账号信息或系统全局代理写入该文件。

## 构建与发布

在仓库根目录运行：

```powershell
pwsh -NoProfile -File .\build.ps1
```

默认发布到 `publish`。可以指定输出目录，或显式复制到一个部署目录：

```powershell
pwsh -NoProfile -File .\build.ps1 -OutputPath D:\package\new-api-manager
pwsh -NoProfile -File .\build.ps1 -DeploymentDirectory D:\NewAPI
```

脚本只使用 `PATH` 中的 `dotnet`；没有硬编码个人目录、缓存目录或代理地址。若 SDK 不在 `PATH`，可传入 `-Dotnet C:\path\to\dotnet.exe`。

## 验证

```powershell
pwsh -NoProfile -File .\verify.ps1
```

验证程序覆盖设置归一化、受管进程的精确路径识别、错误校验和拒绝、更新失败后的二进制/版本标记回滚，以及数据库文件不被更新事务修改。

## 停止与更新安全机制

停止与更新都不会调用 `stop-new-api.exe` 或 `update-new-api.exe`。停止操作会重新检查进程完整路径，确认后才结束唯一匹配的服务进程。若路径不确定、存在多个匹配进程或端口处于异常状态，操作会中止。

更新顺序为：下载官方资产 -> 读取官方 SHA-256 清单 -> 校验 -> 备份当前可执行文件/版本标记 -> 安全停止 -> 原子替换 -> 启动 -> 健康检查。替换、启动或健康检查失败时，管理器恢复旧二进制和版本标记；不会改动 `one-api.db`、日志或密钥。

更新功能只在服务已运行且通过健康检查时可用。网络受限环境可在设置中填写临时 HTTP/HTTPS 代理；该值仅保存为当前用户的本地设置。

## 常见问题

**提示找不到 `new-api.exe`**

打开“设置”，选择实际包含 `new-api.exe` 的目录。不要选择数据库文件或父目录。

**提示端口被其他程序占用**

管理器不会结束外部程序。请检查该端口的占用者，或把设置中的端口改为 New API 实际监听的端口。

**更新被拒绝**

官方 Release 缺少目标 Windows 资产、校验清单或校验结果不一致时，管理器会拒绝安装。请稍后重试或从上游 Release 手动处理。

**更新失败后服务没有恢复**

管理器已保留旧 `new-api.exe` 与版本标记备份。检查本地服务日志和端口占用后再手动启动；数据库和密钥不会因这次更新被修改。

## 上游项目与许可证

- 上游：[`QuantumNous/new-api`](https://github.com/QuantumNous/new-api)
- 上游许可证：[`AGPL-3.0`](https://github.com/QuantumNous/new-api/blob/main/LICENSE)
- 本管理器许可证：[MIT](LICENSE)

使用 New API 前，请自行阅读并遵守上游项目的安装说明、许可证和适用法律。
