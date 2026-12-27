# 交接

只记未完成的工作：目标、进度、已知问题、行不通的办法、下一步。覆盖更新，做完就删；长期有效的内容移到 [AGENTS.md](../AGENTS.md) 或 `docs/` 的其他文档。

## 当前目标

没有进行中的任务。

## 已知问题

按影响从大到小排列，都还没有动手：

1. **浅色模式的次要文字太淡**：对比度约 3.2:1，占位的“–”约 2.0:1，低于 4.5:1 的标准；深色模式正常。颜色来自系统主题的 `TextFillColorSecondaryBrush` 等，集中在 `src/DiskWatcher.App/Themes/Controls.xaml`。实测步骤 `visual` 会列出不达标的文字。
2. **后台线程的异常没有兜底记录，崩溃后磁盘上没有日志**：`App.xaml.cs` 只处理了界面线程的异常。日志的存放位置受 [AGENTS.md](../AGENTS.md) 的写文件规则限制，可考虑 Windows 事件日志。
3. **千位分隔不一致**：“累计”次数有分隔符，“每秒次数”没有（`ByteRateFormatter.FormatIops`）。
4. **PID 重复显示**：查不到名称的进程以“PID 123”为名，后面再附上 PID，成了“PID 123 (PID 123)”（`FileOwnerModels.cs`、`ProcessActionsViewModel.cs`）。

## 下一步

由用户决定先处理哪一项。
