# 开发说明

基于 **.NET 10 LTS + WPF Fluent 主题** 与 **Windows ETW 内核追踪**。面向使用者的介绍见 [README](../README.md)。

## 工作原理

- **物理硬盘、盘符卷与 NTFS 文件夹挂载点全覆盖**：通过 `FindFirstVolumeW`、`GetVolumePathNamesForVolumeNameW`、`IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`（支持多区段跨区卷与 `ERROR_MORE_DATA` 动态扩容）及 `IOCTL_STORAGE_QUERY_PROPERTY` 枚举全部物理硬盘、盘符、无盘符卷及文件夹挂载点；优先零权限打开设备句柄避免唤醒休眠机械硬盘，并监听 `WM_DEVICECHANGE` 自动防抖刷新 U 盘/移动硬盘热插拔。
- **高吞吐非独占 ETW 内核管线**：使用 Windows 8+ `EVENT_TRACE_SYSTEM_LOGGER_MODE` 独立会话（`DiskWatcher-Kernel-Session`），与资源监视器（`resmon.exe`）和平共存；通过有界异步通道（`Channel<DiskIoEvent>`）解耦 ETW 回调与 Win32 元数据解析，物理磁盘模式下仅订阅必要内核标志，内置 `EventsLost` / 队列丢弃计数、外部会话意外停止检测与诊断日志面板。
- **精准拆分 `svchost.exe` 服务与 `System (PID 4)` 线索归因**：结合非阻塞后台刷新的服务目录（`EnumServicesStatusEx`）、短 TTL 线程 `TEB.SubProcessTag` 缓存（`sechost.dll!I_QueryTagInformation`）及 `ProcessStartTimeTicks` 防 PID 复用机制，精准区分同宿主多服务；对 `System (PID 4)` 延迟落盘 I/O 自动关联访问过同一文件的应用/服务线索（写入方优先，只见过读取时会明确标注）；短命进程由 ETW 启动事件还原身份。
- **双模式 I/O 追踪与平滑可视化**：
  - **硬盘读写（默认）**：监听 `DiskIORead` / `DiskIOWrite`，严格对应真实物理盘读写与系统资源监视器指标。
  - **文件读写（可选）**：监听 `FileIORead` / `FileIOWrite`，通过 `FileKey` 关联还原存量已打开文件的物理磁盘号；程序写入缓存与系统随后刷盘只计一次，内存映射文件的读写照常统计。
  - **2 秒滑动窗口平滑与矢量曲线**：消除 ETW 批冲刷锯齿，自定义矢量双通道折线图支持 1 分钟至 24 小时的范围、**对数刻度**、悬停读数，曲线平滑但绝不越过真实采样值，暂停期间如实显示为断开；支持异步 **UTF-8 BOM CSV 导出**（Excel 中文无乱码）。
- **安全进程与服务运维**：支持查看完整命令行（`NtQueryInformationProcess(ProcessCommandLineInformation)` + `ArrayPool` 缓冲）、通过 Shell `SHOpenFolderAndSelectItems` 精准定位含逗号/特殊字符路径的所在目录、停止/重启 Windows 服务（事先列出受影响的依赖服务，重启后按顺序恢复），以及终止进程前二次校验启动时间与进程名防 PID 复用误杀；系统关键进程与同时承载多个服务的共享 `svchost.exe` 禁止直接终止。
- **长时间历史只占固定内存**：最近 5 分钟保留逐秒采样；1 小时与 24 小时曲线分别合并为每 10 秒、每 4 分钟一个平均值，并记下该时段读写最多的程序。
- **会话被外部停止后自动恢复**：1、3、8 秒后各尝试一次；5 分钟内中断超过 3 次视为有其他程序在争用会话，转为提示用户。
- **单实例运行**：ETW 会话名全系统唯一，重复启动时会直接唤回已有窗口（包括隐藏在通知区域的窗口）。

### 安全考虑

- 原生 DLL 不打包进单个 exe：运行时会先把它们解压到用户可写的 `%TEMP%` 再加载，而本程序以管理员身份运行，这会给普通权限的恶意程序留下替换 DLL 提权的机会。
- 出于同样的原因，程序不向普通用户可写的目录写入文件，界面偏好保存在注册表中。

## 构建

需要安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 10.0.405 或同系列（10.0.4xx）的更高版本，具体要求见 `global.json`：

```powershell
# 运行测试并发布自包含版到 dist/win-x64
.\scripts\publish-win-x64.ps1

# 或打包体积更小的框架依赖版（需本机已安装 .NET 10 Desktop Runtime）
.\scripts\publish-win-x64.ps1 -FrameworkDependent

# 验证发布产物能正常启动、建立 ETW 会话并干净退出（需管理员权限）
.\scripts\smoke-test.ps1
```

推送到 `main` 或创建 PR 时，流水线会在 `windows-latest` 上编译、测试、打包并做启动冒烟测试；推送 `v*` 标签会自动发布到 GitHub Releases。手动触发流水线时可以填写 `benchmark`（步骤名或 `all`）运行实测脚本，再填写 `baseline`（完整的提交号）可与另一个版本在同一台机器上对比。

## 项目结构

```text
DiskWatcher/
├── DiskWatcher.slnx                    # .NET 10 解决方案
├── Directory.Build.props               # 共享编译属性、静态分析规则与版本号
├── Directory.Packages.props            # 所有依赖包的版本（各项目的 packages.lock.json 锁定间接依赖）
├── scripts/publish-win-x64.ps1         # 测试与发布脚本（本地与 CI 共用）
├── scripts/smoke-test.ps1              # 发布产物启动冒烟测试
├── scripts/benchmark.ps1               # 在真实 Windows 上实测性能、准确度、异常恢复与无障碍
├── .github/workflows/build-windows.yml # GitHub Actions windows-latest 自动打包流水线
├── src/
│   ├── DiskWatcher.Core/               # 纯 .NET 10 核心层（异步监控引擎、区段/挂载点匹配、2秒滑动平滑聚合、文件归因、服务依赖编排、诊断日志、CSV 导出）
│   ├── DiskWatcher.Windows/            # SafeHandle Win32 IOCTL、ETW 监听、ServiceTag 缓存与安全进程/服务操作
│   ├── DiskWatcher.Presentation/       # 与 WPF 无关的界面逻辑层（ViewModel），可跨平台单元测试
│   └── DiskWatcher.App/                # WPF Fluent 桌面客户端（窗口、折线图等控件、主题样式、对话框、自定义图标）
└── tests/
    ├── DiskWatcher.Core.Tests/         # 核心逻辑单元测试（支持 Linux / Windows 跨平台运行）
    ├── DiskWatcher.Presentation.Tests/ # ViewModel 单元测试（同上）
    └── DiskWatcher.Windows.Tests/      # ETW、进程与服务集成测试（仅在 Windows 管理员权限下运行，否则自动跳过）
```

## 运行测试

```bash
dotnet test DiskWatcher.slnx -c Release
```

编译警告与静态分析（含圈复杂度上限）均按错误处理；CI 还会检查代码格式，提交前可运行 `dotnet format`。修改依赖版本后，请一并提交重新生成的 `packages.lock.json`。
