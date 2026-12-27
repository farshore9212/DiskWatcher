# DiskWatcher

Windows 桌面程序（.NET 10、WPF、ETW 内核追踪），以管理员身份运行，显示哪些程序在读写硬盘。使用者看到的功能见 [README.md](README.md)。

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

- **不得向普通用户可写的目录写文件**（`%TEMP%`、`%LOCALAPPDATA%` 等，日志和崩溃记录也不例外），**不得把原生 DLL 打包进 exe**（运行时会先解压到 `%TEMP%`）。程序以管理员身份运行，恶意程序可借此覆盖系统文件或替换 DLL 来提权。偏好存 HKCU，程序自身的错误写入 Windows 事件日志；只有用户主动导出时才写文件。
- **终止进程前必须核对身份**：PID 会被复用，要用启动时间和进程名确认是用户选中的那个进程；关键系统进程与同时承载多个服务的 `svchost.exe` 禁止终止。误杀会丢数据甚至蓝屏。
- **停止或重启服务前必须先列出受影响的依赖服务，由用户确认**：它们会被一并停掉。查不到依赖关系，或不能确定是哪个服务时，不得操作。
- **用户明确过：以下操作须先征得用户同意。**
  - 推送 `main`。
  - 推送 `v*` 标签：会立即构建并发布到 GitHub Releases。发布前先把 `Directory.Build.props` 和 `src/DiskWatcher.App/app.manifest` 的版本号一起改掉，没有检查会发现两者不一致。再运行 `dotnet restore DiskWatcher.slnx --force-evaluate`，把更新后的 `packages.lock.json` 一并提交，否则 CI 还原会失败。Claude 云端环境推送标签会被拒绝（403），不要反复尝试，请用户自己推送。
  - 触发 Windows 实测：2026-12-26 GitHub 曾以付款失败或达到支出上限为由停用 Actions，停用期间连发布也做不了。
- **用户明确过：界面要简约、优雅、流畅、交互人性化。**

## 验证

界面逻辑写在 `src/DiskWatcher.Presentation`（不依赖 WPF），才能在 Linux 上测试。

Linux 能编译全部项目，但会跳过所有 Windows 集成测试，也看不到真实界面。改动 `DiskWatcher.Windows` 或 `DiskWatcher.App` 后，Linux 上测试全绿不算验证通过：写入量翻倍、文字截断等问题都是在真实 Windows 上才发现的。请按 [docs/windows-testing.md](docs/windows-testing.md) 实测；没有实测的，交付时要说明。

## 什么时候读哪份文档

- 改动统计口径、ETW 采集、进程与服务操作、历史曲线或会话恢复：[docs/development.md](docs/development.md)
- 需要 Windows 上的截图、性能数据或集成测试结果，或想在 Linux 上预览界面：[docs/windows-testing.md](docs/windows-testing.md)

## 协作与交接

多个 AI 工具轮流接手本项目，只能靠仓库里的内容衔接。

1. **开始前**：读交接文档 [docs/STATE.md](docs/STATE.md)（目标、进度、已知问题、下一步），并用 `git status` 和 `git log` 核对是否仍然属实。
2. **改文件前**：先 `git fetch origin`，确认没有落后主分支，也没有落后远端的工作分支（其他工具可能刚推送过）。以下两条命令都应没有输出，否则先合并：
   ```bash
   git log --oneline HEAD..origin/main
   git log --oneline 'HEAD..@{u}'
   ```
3. **每完成一步**：覆盖更新交接文档，和代码一起提交并推送到工作分支，不碰主分支。
4. **项目知识写进仓库**，不要只存在工具的记忆里。新增前先合并旧内容；改动使文档失效时，在同一次提交中修正。新规则先考虑写成测试或代码注释，只有一类任务用到的写进 `docs/`。
5. **不写密钥和个人信息**：仓库是公开的。
