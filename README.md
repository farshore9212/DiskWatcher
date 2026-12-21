# DiskWatcher

基于 **.NET 10 LTS + WPF 原生 Windows 11 Fluent 主题** 与 **Windows ETW 内核追踪** 的硬盘实时读写监控桌面应用，精准查看指定**物理硬盘**或**逻辑盘符/卷**当前有哪些**应用程序、Windows 服务或系统内核**正在读取或写入它。

## 核心特性

- **物理硬盘、盘符卷与 NTFS 文件夹挂载点全覆盖**：通过 `FindFirstVolumeW`、`GetVolumePathNamesForVolumeNameW`、`IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`（支持多区段跨区卷与 `ERROR_MORE_DATA` 动态扩容）及 `IOCTL_STORAGE_QUERY_PROPERTY` 枚举全部物理硬盘、盘符、无盘符卷及文件夹挂载点；优先零权限打开设备句柄避免唤醒休眠机械硬盘，并监听 `WM_DEVICECHANGE` 自动防抖刷新 U 盘/移动硬盘热插拔。
- **高吞吐非独占 ETW 内核管线**：使用 Windows 8+ `EVENT_TRACE_SYSTEM_LOGGER_MODE` 独立会话（`DiskWatcher-Kernel-Session`），与资源监视器（`resmon.exe`）和平共存；通过有界异步通道（`Channel<DiskIoEvent>`）解耦 ETW 回调与 Win32 元数据解析，物理磁盘模式下仅订阅必要内核标志，内置 `EventsLost` / 队列丢弃计数、外部会话意外停止检测与诊断日志面板。
- **精准拆分 `svchost.exe` 服务与 `System (PID 4)` 线索归因**：结合非阻塞后台刷新的服务目录（`EnumServicesStatusEx`）、短 TTL 线程 `TEB.SubProcessTag` 缓存（`sechost.dll!I_QueryTagInformation`）及 `ProcessStartTimeTicks` 防 PID 复用机制，精准区分同宿主多服务；对 `System (PID 4)` 延迟落盘 I/O 自动关联最近读写同一文件的应用/服务线索。
- **双模式 I/O 追踪与平滑可视化**：
  - **物理磁盘 I/O（默认）**：监听 `DiskIORead` / `DiskIOWrite`，严格对应真实物理盘读写与系统资源监视器指标。
  - **包含文件缓存 I/O（可选）**：监听 `FileIORead` / `FileIOWrite`，通过 `FileKey` / `FileObject` 关联还原存量已打开文件的完整路径与物理磁盘号。
  - **2 秒滑动窗口平滑与零分配矢量图**：消除 ETW 批冲刷锯齿，自定义矢量双通道折线图支持 60 秒 / 5 分钟窗口、**对数坐标轴（Log）**、悬停读数；支持全列排序（点击列头）、置顶窗口、排除自身 I/O、多文件明细表及异步 **UTF-8 BOM CSV 导出**（Excel 中文无乱码）。
- **安全进程与服务运维**：支持查看完整命令行（`NtQueryInformationProcess(ProcessCommandLineInformation)` + `ArrayPool` 缓冲）、通过 Shell `SHOpenFolderAndSelectItems` 精准定位含逗号/特殊字符路径的所在目录、停止/重启 Windows 服务，以及终止进程前二次校验启动时间与进程名防 PID 复用误杀。
- **Windows 11 原生 Fluent 主题**：基于 .NET 10 WPF `ThemeMode`，内置多尺寸应用图标，自动跟随系统深浅色并支持一键切换。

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
├── DiskWatcher.slnx                    # .NET 10 解决方案
├── Directory.Build.props               # 共享编译属性与版本号
├── scripts/publish-win-x64.ps1         # Windows 一键编译发布单文件脚本
├── .github/workflows/build-windows.yml # GitHub Actions windows-latest 自动打包流水线
├── src/
│   ├── DiskWatcher.Core/               # 纯 .NET 10 核心层（异步监控引擎、区段/挂载点匹配、2秒滑动平滑聚合、排序、诊断日志、CSV 导出）
│   ├── DiskWatcher.Windows/            # SafeHandle Win32 IOCTL、ETW 监听、ServiceTag 缓存与安全进程/服务操作
│   └── DiskWatcher.App/                # WPF Fluent 桌面客户端（分层 ViewModel、零分配对数/线性折线图、诊断对话框、自定义图标）
└── tests/
    └── DiskWatcher.Core.Tests/         # xUnit 核心逻辑单元测试（支持 Linux / Windows 跨平台运行）
```

## 运行单元测试

```bash
dotnet test DiskWatcher.slnx -c Release
```
