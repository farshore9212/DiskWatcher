# 交接

只记 git 里查不到的：目标、进度、已知问题、行不通的办法、下一步。每完成一步就覆盖更新，已完成的删掉；长期有效的内容移到 [AGENTS.md](../AGENTS.md) 或 `docs/` 的其他文档。

## 目标与进度

在 `v1.3.1`（`origin/main` `9866629`）基础上完成了两轮专家级审计与加固（Pass 1 实现 → 两组全新冷启动专家 Subagent 分别从 Windows Internals/Security 与 WPF/Fluent UX 维度独立挑刺 → Pass 2 全面修复与回归测试）。工作分支：`antigravity/v1.3.1-expert-audit`。

- **Pass 1**：安全加固（`DefaultDllImportSearchPaths(System32)`、CSV 公式注入中和、本地路径校验）、跨盘卷 / 虚拟卷（RAMDisk/VHDX）归属与侧栏展示、单调时钟与 NTP/休眠抗跳变、ETW 热路径与 Fast I/O / 伪设备过滤、`UNICODE_STRING` 边界检查、WOW64 服务标签读取、进程详情弹窗与无盘符/未知 PID 处理、7 尺寸重绘 Fluent 图标与 128×128 Logo、Win32 ABI 布局回归测试。
- **Pass 2（基于双专家挑刺报告全量落地）**：
  - **内核/ETW/安全**：移除 `ProcessDCStart` 误绑（防止伪造启动时间与拆分 PPL 进程行）；修复 `IoEventPipeline` 队满时在生产者线程内联执行控制动作的竞态（改为单一消费线程严格 FIFO 排干独立有序队列）；修复延迟泵线程误杀新启动 ETW 会话的竞态；修复 Fast I/O 键冲突、单调耗时计算、EOF 0 字节读取保护与成功前不污染关联表；修复 `ThreadServiceTag` 进程先开 + `ClientId.UniqueProcess` 核对 + 动态 `TEB64.WowTebOffset`；删除提权进程内加载第三方 Shell 扩展的 `Shell32Native` COM 调用，统一走 `PathDisplay.IsNavigableFileSystemPath`（仅允许安全本地盘符路径）与 `%SystemRoot%\explorer.exe`；增加 `[ModuleInitializer] SetDllDirectoryW("")` 与 `SingleInstanceGuard` 命名事件抢占抗 DoS；强化休眠机械盘零惊醒链（`GetDevicePowerState` 覆盖 `>= 32` 盘号，跳过 `QuerySize`/`GetDriveTypeW`/`QueryLabels`/`QuerySpace`）；服务依赖停止前全量预检 `CanStop`；进程终止补充 `HasKnownName`、镜像路径比对及实时关键进程名复核；修正跨盘卷在“全部硬盘”徽标中重复累加及 NTP/休眠时 `1h/24h` 历史槽位封存。
  - **Presentation/WPF/UX**：加固 `MainViewModel`/`MonitoringSessionViewModel` 销毁后异步竞态；修复 `ColumnChooser` 键盘 `Shift+F10` 双菜单、定位与 `LogsGrid` 列头焦点可达性；修复 `ProcessesGrid` 首次右键展开明细导致菜单失效、列头误触发 `Enter`/`Delete`、打开右键菜单时“仅活跃”行消失、`Clear()` 后详情弹窗失步；修复 `WindowPlacementKeeper` L 形多屏死区验证、最小化前最大化状态保留与 `OnSourceInitialized` 时序；修复 `BringToFront` 关闭后异常与 `SW_RESTORE`；修复 `MoreButton` 高 DPI 偏移、概览卡片改为 `DockPanel` 消除窄宽重叠与收起裁剪、`ProcessDetailsDialog` 2×2 表格防抖动与服务图标、高对比度曲线底色、`TrayIcon`/`BackgroundMode` 键盘菜单锚点与任务栏恢复兜底、`GridKeyboardFocus`/`ProcessIcon`/`BackgroundErrorHandler`/`ClipboardHelper`/`DiagnosticsDialog`/`ToastView` 边缘问题。
- **Windows 真机实测已通过（Run `52931469495`，`4a29c82`，`build-windows.yml` + `benchmark=all`）**：
  - `format`（ubuntu-latest）：通过；
  - `build`（windows-latest）：**326 / 326 全部测试通过（0 跳过、0 失败）**，包含 Core 183 + Presentation 83 + Windows 60（含全部 16 项 `[ElevatedFact]` 提权集成测试）；单文件自包含 `DiskWatcher.exe` 60.23 MB；5 项冒烟测试全部通过；
  - `benchmark=all`（windows-latest）：启动中位 1.09s；轻负载 CPU 11.2% / 最小化 1.7% / 后台托盘 0.5%；硬盘高负载准确度 **100.15%**（0 丢事件，p99=0.3ms）；文件模式高负载 559,806 IOPS 准确度 **100.20%**（0 丢事件）；无障碍 51 控件 / 0 未命名 / 0 内部类型名 / 5 秒刷新焦点保持；13 张真机截图目检通过（浅/深色、1060px 窄宽 `DockPanel` 无重叠、新版 Logo 与图标、`MoreButton` 右对齐、VHD 热插拔 0.8s/1.2s、1h 历史曲线悬停提示、中断自动恢复 0.6s）；持续负载 11,680 文件 / 292 进程零内存/句柄/GDI/线程泄漏。
- **Windows 增量复测已通过（Run `52944433914`，`3ab328e`，`heavy-logical,accessibility,visual`）**：
  - `format`（34s）通过；`build`（1m38s）**326 / 326 全部测试通过（0 跳过）** + 5/5 冒烟通过；
  - `heavy-logical`（572,584 IOPS）：`_snapshotWaiting` 让出补修生效，UI 响应从最大 `5000.7 ms` 降至 **p50 0.1 / p95 0.2 / p99 13.9 / 最大 30.4 ms**（`ETW EventsLost = 0`，冷启动 Tier-0 JIT 下内部队列丢弃如实计数）；
  - `accessibility` + `visual`：5 秒刷新焦点保持通过，`F1` 通过；`Esc` 释放焦点追踪并滚回表首生效，`light.jpg` / `dark.jpg` 首行准确显示最忙的 `loadgen.exe`，`light-detail.jpg` 成功展开 `loadgen.exe 读写的文件` 明细面板；浅/深色对比度均为 **132 / 0 低于 4.5:1**。

## 已知问题

目前没有已知代码缺陷。

## 尚未验证

- 真实物理硬件特定场景（CI 虚拟机无对应硬件）：真实停转休眠机械盘（含 BitLocker 锁定卷）、L 形/混合 DPI 多显示器拖动与恢复、真实 U 盘、系统高对比度主题、后台线程真实崩溃全流程与 `-FrameworkDependent` 打包实跑。

## 行不通的办法

- 不得将 `kernel.ProcessDCStart` 接入 `OnProcessStart`：DCStart 事件时间戳为会话启动时刻而非进程实际创建时间，会伪造 `ProcessStartTimeTicks`、拆裂 PPL 进程行并误报 `ProcessStarted`。
- 不得在提权进程内调用 `Shell32` COM（`SHParseDisplayName`/`SHOpenFolderAndSelectItems`）：会向管理员进程加载第三方 Shell 扩展，应统一通过 `%SystemRoot%\explorer.exe` 定位安全本地路径。
- 不得在 `IoEventPipeline` 队满的 `OnItemDropped` 回调（ETW 生产者线程）中内联执行控制动作：会与单线程消费者产生状态竞态并阻塞 ETW 泵。

## 下一步

1. 征得用户同意后，将 `antigravity/v1.3.1-expert-audit` 合并并推送到 `main`。
2. 合并 `main` 后由用户按需改版本号（同步 `Directory.Build.props` 与 `app.manifest` 并更新 `packages.lock.json`）后推送新版本标签发布。
