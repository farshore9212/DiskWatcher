# DiskWatcher

基于 **.NET 10 LTS + WPF 原生 Windows 11 Fluent 主题** 与 **Windows ETW 内核追踪** 的硬盘实时读写监控桌面应用，精准查看指定**物理硬盘**或**逻辑盘符/卷**当前有哪些**应用程序、Windows 服务或系统内核**正在读取或写入它。

## 核心特性

- **物理硬盘、盘符卷与 NTFS 文件夹挂载点全覆盖**：通过 `FindFirstVolumeW`、`GetVolumePathNamesForVolumeNameW`、`IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`（支持多区段跨区卷与 `ERROR_MORE_DATA` 动态扩容）及 `IOCTL_STORAGE_QUERY_PROPERTY` 枚举全部物理硬盘、盘符、无盘符卷及文件夹挂载点；优先零权限打开设备句柄避免唤醒休眠机械硬盘，并监听 `WM_DEVICECHANGE` 自动防抖刷新 U 盘/移动硬盘热插拔。
- **高吞吐非独占 ETW 内核管线**：使用 Windows 8+ `EVENT_TRACE_SYSTEM_LOGGER_MODE` 独立会话（`DiskWatcher-Kernel-Session`），与资源监视器（`resmon.exe`）和平共存；通过有界异步通道（`Channel<DiskIoEvent>`）解耦 ETW 回调与 Win32 元数据解析，物理磁盘模式下仅订阅必要内核标志，内置 `EventsLost` / 队列丢弃计数、外部会话意外停止检测与诊断日志面板。
- **精准拆分 `svchost.exe` 服务与 `System (PID 4)` 线索归因**：结合非阻塞后台刷新的服务目录（`EnumServicesStatusEx`）、短 TTL 线程 `TEB.SubProcessTag` 缓存（`sechost.dll!I_QueryTagInformation`）及 `ProcessStartTimeTicks` 防 PID 复用机制，精准区分同宿主多服务；对 `System (PID 4)` 延迟落盘 I/O 自动关联访问过同一文件的应用/服务线索（写入方优先，只见过读取时会明确标注）；短命进程由 ETW 启动事件还原身份。
- **双模式 I/O 追踪与平滑可视化**：
  - **物理磁盘 I/O（默认）**：监听 `DiskIORead` / `DiskIOWrite`，严格对应真实物理盘读写与系统资源监视器指标。
  - **包含文件缓存 I/O（可选）**：监听 `FileIORead` / `FileIOWrite`，通过 `FileKey` 关联还原存量已打开文件的物理磁盘号；程序写入缓存与系统随后刷盘只计一次，内存映射文件的读写照常统计。
  - **2 秒滑动窗口平滑与零分配矢量图**：消除 ETW 批冲刷锯齿，自定义矢量双通道折线图支持 60 秒 / 5 分钟窗口、**对数坐标轴（Log）**、悬停读数，暂停期间如实显示为断开；支持全列排序（点击列头）、置顶窗口、排除自身 I/O、多文件明细表及异步 **UTF-8 BOM CSV 导出**（Excel 中文无乱码）。
- **安全进程与服务运维**：支持查看完整命令行（`NtQueryInformationProcess(ProcessCommandLineInformation)` + `ArrayPool` 缓冲）、通过 Shell `SHOpenFolderAndSelectItems` 精准定位含逗号/特殊字符路径的所在目录、停止/重启 Windows 服务（事先列出受影响的依赖服务，重启后按顺序恢复），以及终止进程前二次校验启动时间与进程名防 PID 复用误杀；系统关键进程与同时承载多个服务的共享 `svchost.exe` 禁止直接终止。
- **单实例运行**：ETW 会话名全系统唯一，重复启动时会直接激活已有窗口。
- **Windows 11 原生 Fluent 主题**：基于 .NET 10 WPF `ThemeMode`，内置多尺寸应用图标，自动跟随系统深浅色并支持一键切换。

## 系统要求与权限

- **操作系统**：Windows 10（1809+）或 Windows 11（x64）
- **权限要求**：**管理员权限（UAC）**。ETW 内核磁盘事件订阅、跨进程命令行读取与 Windows 服务控制需要管理员权限，应用内置 `app.manifest` 会在启动时自动请求提权。

## 快速获取可执行文件

### 方式一：从 GitHub Releases / Actions 直接下载预编译版本

- **GitHub Releases（推荐）**：推送 `v*` 版本标签后自动发布 `DiskWatcher-win-x64.zip`（不占用 Actions Artifact 存储配额），下载后**完整解压**，双击其中的 `DiskWatcher.exe` 即可运行，无需额外安装 .NET Runtime。
- **GitHub Actions**：每次推送到 `main` 分支后，流水线（`windows-latest`）自动完成编译、测试、打包与启动冒烟测试（如账号 Actions 存储配额充足也会同步上传 Artifact）。

> **为什么 exe 旁边还有几个 DLL？** 它们是 WPF 的原生组件，移动程序时请一起移动。若打包进单个 exe，运行时会先把它们解压到用户可写的 `%TEMP%` 再加载；本程序以管理员身份运行，这会给普通权限的恶意程序留下替换 DLL 提权的机会。出于同样的原因，建议把程序放在 `C:\Program Files` 等普通用户不可写的目录中。

### 方式二：在 Windows 本地一键构建打包

需要安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)：

```powershell
# 运行测试并发布自包含版到 dist/win-x64
.\scripts\publish-win-x64.ps1

# 或打包体积更小的框架依赖版（需本机已安装 .NET 10 Desktop Runtime）
.\scripts\publish-win-x64.ps1 -FrameworkDependent

# 验证发布产物能正常启动、建立 ETW 会话并干净退出（需管理员权限）
.\scripts\smoke-test.ps1
```

## 项目结构

```text
DiskWatcher/
├── DiskWatcher.slnx                    # .NET 10 解决方案
├── Directory.Build.props               # 共享编译属性与版本号
├── scripts/publish-win-x64.ps1         # 测试与发布脚本（本地与 CI 共用）
├── scripts/smoke-test.ps1              # 发布产物启动冒烟测试
├── .github/workflows/build-windows.yml # GitHub Actions windows-latest 自动打包流水线
├── src/
│   ├── DiskWatcher.Core/               # 纯 .NET 10 核心层（异步监控引擎、区段/挂载点匹配、2秒滑动平滑聚合、文件归因、服务依赖编排、诊断日志、CSV 导出）
│   ├── DiskWatcher.Windows/            # SafeHandle Win32 IOCTL、ETW 监听、ServiceTag 缓存与安全进程/服务操作
│   ├── DiskWatcher.Presentation/       # 与 WPF 无关的界面逻辑层（ViewModel），可跨平台单元测试
│   └── DiskWatcher.App/                # WPF Fluent 桌面客户端（窗口、对数/线性折线图控件、诊断对话框、自定义图标）
└── tests/
    ├── DiskWatcher.Core.Tests/         # 核心逻辑单元测试（支持 Linux / Windows 跨平台运行）
    ├── DiskWatcher.Presentation.Tests/ # ViewModel 单元测试（同上）
    └── DiskWatcher.Windows.Tests/      # ETW、进程与服务集成测试（仅在 Windows 管理员权限下运行，否则自动跳过）
```

## 运行测试

```bash
dotnet test DiskWatcher.slnx -c Release
```
