# DiskWatcher

Windows 桌面程序（.NET 10、WPF、ETW 内核追踪），以管理员身份运行，显示哪些程序在读写硬盘。使用者看到的功能见 [README.md](README.md)。

## 分层

- `src/DiskWatcher.Core`：统计、归因、历史、导出，不依赖任何平台。
- `src/DiskWatcher.Presentation`：ViewModel，只依赖 Core，不得引用 WPF。界面逻辑写在这里，才能在 Linux 上测试。
- `src/DiskWatcher.Windows`：ETW、Win32、进程与服务操作，只依赖 Core。
- `src/DiskWatcher.App`：WPF 窗口、控件、样式，负责组装以上三层。

## 命令

```bash
dotnet test DiskWatcher.slnx -c Release   # 全部测试；警告按错误处理
dotnet format DiskWatcher.slnx            # 提交前运行，CI 会检查格式
```

需要 10.0.4xx 的 .NET SDK（10.0.405 或更高）。Ubuntu 软件源中的版本太旧，请用微软的安装脚本：

```bash
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --jsonfile global.json --install-dir ~/.dotnet && export PATH=~/.dotnet:$PATH
```

## 不可违反

- **不得向普通用户可写的目录写文件**（`%TEMP%`、`%LOCALAPPDATA%` 等，日志和崩溃记录也不例外），**不得把原生 DLL 打包进 exe**（运行时会先解压到 `%TEMP%`）。程序以管理员身份运行，恶意程序可借此覆盖系统文件或替换 DLL 来提权。偏好存 HKCU；只有用户主动导出时才写文件。
- **终止进程、停止服务前必须核对身份**：PID 会被复用，要用启动时间和进程名确认是用户选中的那个进程；关键系统进程与同时承载多个服务的 `svchost.exe` 禁止终止。误杀会丢数据甚至蓝屏。
- **用户明确过：以下操作须先征得用户同意。**
  - 推送 `main`。
  - 推送 `v*` 标签：会立即构建并发布到 GitHub Releases。发布前先把 `Directory.Build.props` 和 `src/DiskWatcher.App/app.manifest` 的版本号一起改掉，没有检查会发现两者不一致。
  - 触发 Windows 实测：私有仓库的 Actions 额度有限，用尽后连发布也会停（2026-12-26 发生过）。
- **用户明确过：界面要简约、优雅、流畅、交互人性化。**

## 验证

Linux 能编译全部项目，但会跳过所有 Windows 集成测试，也看不到界面。改动 `DiskWatcher.Windows` 或 `DiskWatcher.App` 后，Linux 上测试全绿不算验证通过：写入量翻倍、文字截断等问题都是在真实 Windows 上才发现的。请按 [docs/windows-testing.md](docs/windows-testing.md) 实测；没有实测的，交付时要说明。

## 什么时候读哪份文档

- 接续未完成的工作，或想了解已知问题：[docs/STATE.md](docs/STATE.md)
- 改动统计口径、ETW 采集、进程与服务操作、历史曲线或会话恢复：[docs/development.md](docs/development.md)
- 需要 Windows 上的截图、性能数据或集成测试结果：[docs/windows-testing.md](docs/windows-testing.md)

## 维护这些文档

1. 接续未完成的工作时先读交接文档 `docs/STATE.md`，暂停或交接前更新它。
2. 改动使文档内容失效时，在同一次提交中修正。
3. 新规则先考虑写成测试或代码注释，只有一类任务用到的写进 `docs/`。
