# 交接

只记 git 里查不到的：目标、进度、已知问题、行不通的办法、下一步。每完成一步就覆盖更新，已完成的删掉；长期有效的内容移到 [AGENTS.md](../AGENTS.md) 或 `docs/` 的其他文档。

## 目标与进度

在 `v1.3.1`（`9866629`）基础上完成两轮专家级审计、加固与真机 Windows 实测（Run `52931469495` + Run `52944433914`），并已按用户批准合入 `main`。工作分支：`antigravity/v1.3.1-expert-audit`（已同步至 `main`）。

- **Pass 1**：安全加固（`DefaultDllImportSearchPaths(System32)`、CSV 公式注入中和、本地路径校验）、跨盘卷 / 虚拟卷（RAMDisk/VHDX）归属与侧栏展示、单调时钟与 NTP/休眠抗跳变、ETW 热路径与 Fast I/O / 伪设备过滤、`UNICODE_STRING` 边界检查、WOW64 服务标签读取、进程详情弹窗与无盘符/未知 PID 处理、7 尺寸重绘 Fluent 图标与 128×128 Logo、Win32 ABI 布局回归测试。
- **Pass 2（基于双专家挑刺报告全量落地）**：
  - **内核/ETW/安全**：移除 `ProcessDCStart` 误绑；`IoEventPipeline` 独立有序控制队列严格单消费线程 FIFO 执行；修复延迟泵线程误杀新会话竞态；Fast I/O 键/单调耗时/EOF/状态守卫；`ThreadServiceTag` 进程先开 + `ClientId.UniqueProcess` 核对 + 动态 `TEB64.WowTebOffset`；删除提权进程内 `Shell32Native` COM 调用，统一走 `PathDisplay.IsNavigableFileSystemPath` 与 `%SystemRoot%\explorer.exe`；`[ModuleInitializer] SetDllDirectoryW("")` 与 `SingleInstanceGuard` 抗抢占 DoS；休眠机械盘零惊醒链（覆盖 `>= 32` 盘号）；依赖服务停止前全量预检 `CanStop`；进程终止补充 `HasKnownName`/路径/实时关键名核对；`AllDisksBadge` 跨盘去重与 NTP/休眠 `1h/24h` 槽位封存。
  - **Presentation/WPF/UX**：`MainViewModel`/`MonitoringSessionViewModel` 销毁竞态守卫；`ColumnChooser` 键盘可达与单菜单修复；`ProcessesGrid` 底部行首次右键延迟展开、列头按键防护、菜单钉行与 `Clear()` 实例复用；`WindowPlacementKeeper` L 形多屏工作区校验与最小化前最大化状态保留；`BringToFront` 关闭守卫与 `SW_RESTORE`；`MoreButton` 高 DPI 偏移、概览卡片 `DockPanel`、`ProcessDetailsDialog` 2×2 稳态布局与服务图标、高对比度曲线底色、`TrayIcon`/`BackgroundMode` 键盘菜单锚点与恢复兜底、`GridKeyboardFocus`/`ProcessIcon`/`BackgroundErrorHandler`/`ClipboardHelper`/`DiagnosticsDialog`/`ToastView` 加固。
- **Windows 真机实测已通过（Run `52931469495` + Run `52944433914`）**：
  - `format` 通过；`build` **326 / 326 全部测试通过（0 跳过、0 警告、0 错误）** + 5/5 冒烟通过，单文件 `DiskWatcher.exe` 60.23 MB；
  - `benchmark=all` + 增量复测：启动中位 1.09s；轻载 CPU 11.2% / 最小化 1.7% / 后台托盘 0.5%；硬盘高负载准确度 **100.15%**（0 丢事件，p99=0.3ms）；文件模式高负载 572,584 IOPS 下 UI 响应 **p50 0.1 / p95 0.2 / p99 13.9 / 最大 30.4 ms**（`ETW EventsLost = 0`）；无障碍与 5 秒刷新焦点保持通过，`Esc` 收起明细释放焦点并滚回表首生效，浅/深色对比度均为 **132 / 0 低于 4.5:1**；持续高变更 11,680 文件 / 292 进程零泄漏；VHD 热插拔 0.8s/1.2s 与异常恢复 0.6s 通过。

## 已知问题

目前没有已知代码缺陷。

## 尚未验证

- 真实物理硬件特定场景（CI 虚拟机无对应硬件）：真实停转休眠机械盘（含 BitLocker 锁定卷）、L 形/混合 DPI 多显示器拖动与恢复、真实 U 盘、系统高对比度主题、后台线程真实崩溃全流程与 `-FrameworkDependent` 打包实跑。

## 行不通的办法

- 不得将 `kernel.ProcessDCStart` 接入 `OnProcessStart`：DCStart 事件时间戳为会话启动时刻而非进程实际创建时间，会伪造 `ProcessStartTimeTicks`、拆裂 PPL 进程行并误报 `ProcessStarted`。
- 不得在提权进程内调用 `Shell32` COM（`SHParseDisplayName`/`SHOpenFolderAndSelectItems`）：会向管理员进程加载第三方 Shell 扩展，应统一通过 `%SystemRoot%\explorer.exe` 定位安全本地路径。
- 不得在 `IoEventPipeline` 队满的 `OnItemDropped` 回调（ETW 生产者线程）中内联执行控制动作：会与单线程消费者产生状态竞态并阻塞 ETW 泵。

## 下一步

1. 等待 `main` 分支流水线通过。
2. 如需发布新版本（例如 `v1.4.0`），征得用户同意后同步更新 `Directory.Build.props` 与 `src/DiskWatcher.App/app.manifest` 版本号、运行 `dotnet restore DiskWatcher.slnx --force-evaluate` 提交更新后的 `packages.lock.json`，再由用户推送对应 `v*` 标签。
