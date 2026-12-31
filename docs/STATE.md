# 交接

只记 git 里查不到的：目标、进度、已知问题、行不通的办法、下一步。每完成一步就覆盖更新，已完成的删掉；长期有效的内容移到 [AGENTS.md](../AGENTS.md) 或 `docs/` 的其他文档。

## 目标与进度

在 `v1.3.1`（`origin/main` `9866629`）基础上完成了两轮专家级审计与加固（Pass 1 实现 → 两组全新冷启动专家 Subagent 分别从 Windows Internals/Security 与 WPF/Fluent UX 维度独立挑刺 → Pass 2 全面修复与回归测试）。工作分支：`antigravity/v1.3.1-expert-audit`。

- **Pass 1**：安全加固（`DefaultDllImportSearchPaths(System32)`、CSV 公式注入中和、本地路径校验）、跨盘卷 / 虚拟卷（RAMDisk/VHDX）归属与侧栏展示、单调时钟与 NTP/休眠抗跳变、ETW 热路径与 Fast I/O / 伪设备过滤、`UNICODE_STRING` 边界检查、WOW64 服务标签读取、进程详情弹窗与无盘符/未知 PID 处理、7 尺寸重绘 Fluent 图标与 128×128 Logo、Win32 ABI 布局回归测试。
- **Pass 2（基于双专家挑刺报告全量落地）**：
  - **内核/ETW/安全**：移除 `ProcessDCStart` 误绑（防止伪造启动时间与拆分 PPL 进程行）；修复 `IoEventPipeline` 队满时在生产者线程内联执行控制动作的竞态（改为单一消费线程严格 FIFO 排干独立有序队列）；修复延迟泵线程误杀新启动 ETW 会话的竞态；修复 Fast I/O 键冲突、单调耗时计算、EOF 0 字节读取保护与成功前不污染关联表；修复 `ThreadServiceTag` 进程先开 + `ClientId.UniqueProcess` 核对 + 动态 `TEB64.WowTebOffset`；删除提权进程内加载第三方 Shell 扩展的 `Shell32Native` COM 调用，统一走 `PathDisplay.IsNavigableFileSystemPath`（仅允许安全本地盘符路径）与 `%SystemRoot%\explorer.exe`；增加 `[ModuleInitializer] SetDllDirectoryW("")` 与 `SingleInstanceGuard` 命名事件抢占抗 DoS；强化休眠机械盘零惊醒链（`GetDevicePowerState` 覆盖 `>= 32` 盘号，跳过 `QuerySize`/`GetDriveTypeW`/`QueryLabels`/`QuerySpace`）；服务依赖停止前全量预检 `CanStop`；进程终止补充 `HasKnownName`、镜像路径比对及实时关键进程名复核；修正跨盘卷在“全部硬盘”徽标中重复累加及 NTP/休眠时 `1h/24h` 历史槽位封存。
  - **Presentation/WPF/UX**：加固 `MainViewModel`/`MonitoringSessionViewModel` 销毁后异步竞态；修复 `ColumnChooser` 键盘 `Shift+F10` 双菜单、定位与 `LogsGrid` 列头焦点可达性；修复 `ProcessesGrid` 首次右键展开明细导致菜单失效、列头误触发 `Enter`/`Delete`、打开右键菜单时“仅活跃”行消失、`Clear()` 后详情弹窗失步；修复 `WindowPlacementKeeper` L 形多屏死区验证、最小化前最大化状态保留与 `OnSourceInitialized` 时序；修复 `BringToFront` 关闭后异常与 `SW_RESTORE`；修复 `MoreButton` 高 DPI 偏移、概览卡片改为 `DockPanel` 消除窄宽重叠与收起裁剪、`ProcessDetailsDialog` 2×2 表格防抖动与服务图标、高对比度曲线底色、`TrayIcon`/`BackgroundMode` 键盘菜单锚点与任务栏恢复兜底、`GridKeyboardFocus`/`ProcessIcon`/`BackgroundErrorHandler`/`ClipboardHelper`/`DiagnosticsDialog`/`ToastView` 边缘问题。
- **Linux 已验证**：`dotnet build DiskWatcher.slnx -c Release` 0 警告 0 错误（含 `TreatWarningsAsErrors`、`AnalysisLevel=latest-recommended`、`CA1502 <= 15`）；`dotnet test DiskWatcher.slnx -c Release` 通过 **310** 项测试（Core 183 + Presentation 83 + Windows 非提权 44；Windows `[ElevatedFact]` 16 项在 Linux 上跳过）；`dotnet format DiskWatcher.slnx --verify-no-changes` 无差异；`packages.lock.json` 未变动。

## 已知问题

目前没有已知代码缺陷；以下 Windows 运行时行为尚未在真实 Windows 上执行实测。

## 尚未验证

改动涉及 `DiskWatcher.Windows` 与 `DiskWatcher.App`，以下项需在真实 Windows 10/11（管理员权限）按 [windows-testing.md](windows-testing.md) 实测：

- 全部 16 项 `[ElevatedFact]` Windows 集成测试（`EtwDiskIoMonitorTests`、`ProcessAndServiceTests`、`WindowsErrorLogTests`），特别是逻辑文件模式 Fast I/O 吞吐/延迟、`ProcessStart` 归因、多服务共享 `svchost.exe` 识别与终止拦截。
- Windows 视觉与交互实测（`visual`、`heavy-disk`、`heavy-logical`、`hotplug`）：
  - 概览卡片 `DockPanel` 在窄宽（1060px）与收起曲线时的自适应表现；
  - `ProcessesGrid` 底部行首次右键菜单与明细面板延迟展开、`Shift+F10` 在 `ProcessesGrid`/`LogsGrid` 列头呼出 `ColumnChooser`；
  - `ProcessDetailsDialog` 高速读写下的 2×2 稳定布局与服务图标、`DiagnosticsDialog` `Ctrl+C` 与“复制全部日志”、`MoreButton` 在 125%/150% DPI 下的对齐；
  - L 形/异分辨率多显示器及混合 DPI 下 `WindowPlacementKeeper` 的位置恢复与最小化后关闭的最大化状态保留；
  - 真实停转休眠机械盘（含 `Disk >= 32` 或 BitLocker 锁定卷）扫描零唤醒与唤醒后“休眠中”自动清除；
  - 资源管理器重启后 `TrayIcon` 恢复与失败回退显示主窗口、键盘菜单键弹出托盘菜单位置；
  - 真实系统高对比度主题下的 `ChartSurfaceBrush` 与文本对比度；
  - 新版 `DiskWatcher.ico` 与 `DiskWatcherLogo.png` 在任务栏、标题栏、托盘与“关于”弹窗中的渲染效果。
- 后台线程真实崩溃全流程与 `-FrameworkDependent` 打包实跑。

## 行不通的办法

- 不得将 `kernel.ProcessDCStart` 接入 `OnProcessStart`：DCStart 事件时间戳为会话启动时刻而非进程实际创建时间，会伪造 `ProcessStartTimeTicks`、拆裂 PPL 进程行并误报 `ProcessStarted`。
- 不得在提权进程内调用 `Shell32` COM（`SHParseDisplayName`/`SHOpenFolderAndSelectItems`）：会向管理员进程加载第三方 Shell 扩展，应统一通过 `%SystemRoot%\explorer.exe` 定位安全本地路径。
- 不得在 `IoEventPipeline` 队满的 `OnItemDropped` 回调（ETW 生产者线程）中内联执行控制动作：会与单线程消费者产生状态竞态并阻塞 ETW 泵。

## 下一步

1. 征得用户同意后，在真实 Windows 环境或手动触发 `windows-verify.yml`（需用户批准后方可触发 Actions）运行集成测试与视觉/负载验收。
2. Windows 实测通过且征得用户同意后，再合并推送 `main` 并由用户按需发布新版本标签。
