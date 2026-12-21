# DiskWatcher

基于 **.NET 10 LTS + WPF 原生 Windows 11 Fluent 主题** 与 **Windows ETW 内核追踪** 的硬盘实时读写监控桌面应用，精准查看指定**物理硬盘**或**逻辑盘符/卷**当前有哪些**应用程序、Windows 服务或系统内核**正在读取或写入它。

## 核心特性

- **物理硬盘 & 盘符卷双粒度监控**：通过 Win32 `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`、`IOCTL_STORAGE_QUERY_PROPERTY` 与 `QueryDosDevice` 枚举所有物理硬盘（含型号、NVMe/SATA/USB 总线、容量）及盘符区段；左侧导航栏实时展示各盘活动吞吐徽章，点击任意物理盘或盘符即时聚焦监控。
- **非独占 ETW 内核会话**：使用 Windows 8+ `EVENT_TRACE_SYSTEM_LOGGER_MODE` 独立会话（`DiskWatcher-Kernel-Session`），与系统自带的资源监视器（`resmon.exe`）、Process Monitor 等工具和平共存，不抢占单一 `NT Kernel Logger`。
- **精准拆分 `svchost.exe` Windows 服务**：结合服务控制管理器（`EnumServicesStatusEx`）与发起 I/O 线程的 `TEB.SubProcessTag`（x64 `TEB + 0x1720`）+ `sechost.dll!I_QueryTagInformation`，即使多个服务共享同一个 `svchost.exe`，也能按具体服务分别显示速率、IOPS 与文件路径。
- **双模式 I/O 追踪**：
  - **物理磁盘 I/O（默认）**：监听 `DiskIORead` / `DiskIOWrite`，严格对应真实物理盘读写与系统资源监视器指标。
  - **包含文件缓存 I/O（可选）**：监听 `FileIORead` / `FileIOWrite`，可排查命中 Windows 文件内存缓存的读写行为。
- **实时可视化与历史导出**：内置自定义矢量双通道实时读写折线图（60 秒 / 5 分钟窗口、鼠标悬停读数）、单进程多文件读写明细表、有界环形历史活动日志及 **UTF-8 BOM CSV 导出**（Excel 中文无乱码）。
- **进程与服务快捷运维**：支持查看完整命令行（通过 `NtQueryInformationProcess(ProcessCommandLineInformation)` 无需 `PROCESS_VM_READ`）、打开程序/文件所在文件夹、复制路径、停止/重启 Windows 服务以及带系统关键进程保护的终止进程操作。
- **Windows 11 原生 Fluent 主题**：基于 .NET 10 WPF `ThemeMode`，自动跟随系统深浅色，并支持一键切换浅色/深色/跟随系统。

## 系统要求与权限

- **操作系统**：Windows 10（1809+）或 Windows 11（x64）
- **权限要求**：**管理员权限（UAC）**。ETW 内核磁盘事件订阅、跨进程命令行读取与 Windows 服务控制需要管理员权限，应用内置 `app.manifest` 会在启动时自动请求提权。

## 快速获取可执行文件

### 方式一：从 GitHub Releases / Actions 直接下载预编译单文件 `.exe`

- **GitHub Releases（推荐）**：推送 `v*` 版本标签后自动发布 `DiskWatcher-win-x64.zip`（不占用 Actions Artifact 存储配额），下载解压后双击 `DiskWatcher.exe` 即可运行，无需额外安装 .NET Runtime。
- **GitHub Actions**：每次推送到 `main` 分支后，流水线（`windows-latest`）自动完成编译、单元测试与单文件打包（如账号 Actions 存储配额充足也会同步上传 Artifact）。

### 方式二：在 Windows 本地一键构建打包

需要安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)：

```powershell
# 运行单元测试并打包单文件自包含 dist/win-x64/DiskWatcher.exe
.\scripts\publish-win-x64.ps1

# 或打包体积更小的框架依赖版（需本机已安装 .NET 10 Desktop Runtime）
.\scripts\publish-win-x64.ps1 -FrameworkDependent
```

## 项目结构

```text
DiskWatcher/
├── DiskWatcher.slnx                  # .NET 10 解决方案
├── Directory.Build.props             # 共享编译属性
├── scripts/publish-win-x64.ps1       # Windows 一键编译发布单文件脚本
├── .github/workflows/build-windows.yml # GitHub Actions windows-latest 自动打包流水线
├── src/
│   ├── DiskWatcher.Core/             # 纯 .NET 10 核心层（模型、区段/路径匹配、滑动窗口聚合、CSV 导出）
│   ├── DiskWatcher.Windows/          # Win32 IOCTL、ETW 监听、ServiceTag 解析与服务/进程操作
│   └── DiskWatcher.App/              # WPF Fluent 桌面客户端（MVVM、自定义矢量折线图）
└── tests/
    └── DiskWatcher.Core.Tests/       # xUnit 核心逻辑单元测试（支持 Linux / Windows 跨平台运行）
```

## 运行单元测试

```bash
dotnet test DiskWatcher.slnx -c Release
```
