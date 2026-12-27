# 交接

只记 git 里查不到的：目标、进度、已知问题、行不通的办法、下一步。每完成一步就覆盖更新，已完成的删掉；长期有效的内容移到 [AGENTS.md](../AGENTS.md) 或 `docs/` 的其他文档。

## 目标与进度

浅色模式次要文字太淡的问题已改好（`ThemePalette.UpdateTextColors`），在 Linux 的 Wine 预览中对比度为 4.8:1 以上，**还差在真实 Windows 上确认**。工作分支：`claude/blissful-lamport-drwkay`。

## 已知问题

按影响从大到小排列，都还没有动手：

1. **后台线程的异常没有兜底记录，崩溃后磁盘上没有日志**：`App.xaml.cs` 只处理了界面线程的异常。日志的存放位置受 [AGENTS.md](../AGENTS.md) 的写文件规则限制，可考虑 Windows 事件日志。
2. **千位分隔不一致**：“累计”次数有分隔符，“每秒次数”没有（`ByteRateFormatter.FormatIops`）。
3. **PID 重复显示**：查不到名称的进程以“PID 123”为名，后面再附上 PID，成了“PID 123 (PID 123)”（`FileOwnerModels.cs`、`ProcessActionsViewModel.cs`）。

## 尚未验证

- 浅色模式的新文字颜色：在 Windows 上运行实测步骤 `visual`，预期“对比度 浅色”低于 4.5 的只剩正在淡出的行。高对比度主题下应沿用系统颜色，也没有实际看过。
- 框架依赖版（`-FrameworkDependent`）能正常打包，但没有实际运行过。
- 热插拔只用虚拟硬盘测过，没有试过真实 U 盘。
- 没有试过在缩放比例不同的显示器之间拖动窗口。

## 行不通的办法

目前没有与未完成工作相关的。已得出结论的见 [development.md](development.md) 与 [windows-testing.md](windows-testing.md)。

## 下一步

征得用户同意后运行 `visual` 实测；之后由用户决定先处理哪个已知问题。
