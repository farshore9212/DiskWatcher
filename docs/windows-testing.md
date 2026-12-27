# 在真实 Windows 上测试

没有 Windows 电脑时，用 GitHub Actions 手动触发 `build-windows.yml`。它测试的是**已推送**的分支；推送工作分支不会自动触发流水线。触发前先征得用户同意（原因见 [AGENTS.md](../AGENTS.md)），并只选需要的步骤。

不要为了截图往流水线里加临时提交，实测脚本已经会截图。

## 触发

```bash
# 只编译、运行全部测试和启动冒烟测试，约 2–3 分钟
gh api -X POST 'repos/{owner}/{repo}/actions/workflows/build-windows.yml/dispatches' -f ref=<分支>

# 另外运行实测步骤；baseline 可选，与另一个版本在同一台机器上交替对比，约多用 7 分钟
gh api -X POST 'repos/{owner}/{repo}/actions/workflows/build-windows.yml/dispatches' -f ref=<分支> \
  -f 'inputs[benchmark]=light,visual' -f 'inputs[baseline]=<完整的提交号>'
```

`benchmark` 填逗号分隔的步骤名，或用 `all` 运行全部步骤（约 7 分钟）：

| 改动了什么 | 步骤 |
| --- | --- |
| 布局、颜色、文字 | `visual`（深浅色与最小窗口的截图、文字对比度） |
| 键盘操作、控件 | `accessibility` |
| ETW 采集、统计口径 | `heavy-disk`、`heavy-logical`（与实际读写量对比、丢事件数、界面响应） |
| 监控会话、启停、退出 | `session-killed`、`toggle`、`background`、`kill-restart` |
| 硬盘识别 | `hotplug` |
| 性能、内存 | `startup`、`light`、`soak`，并填写 `baseline` |

## 查看结果

```bash
gh api 'repos/{owner}/{repo}/actions/runs?event=workflow_dispatch&per_page=3' --jq '.workflow_runs[] | [.id, .head_sha, .status, .conclusion] | @tsv'
gh api 'repos/{owner}/{repo}/actions/runs/<run id>/jobs' --jq '.jobs[] | [.id, .name, .conclusion] | @tsv'
gh api 'repos/{owner}/{repo}/actions/jobs/<benchmark 的 job id>/logs' > benchmark.log
grep -oE 'RESULT .*|ERROR .*|NOT FOUND.*|NOT EXPORTED.*|LOW .*' benchmark.log   # LOW：对比度低于 4.5:1 的文字
```

任务几秒内就失败且没有日志，多半是账户付款失败或达到支出上限：用 `gh api 'repos/{owner}/{repo}/check-runs/<job id>/annotations'` 查看原因，由用户处理。

截图以 Base64 写在日志里，因为 Artifact 的存储配额可能已用尽。还原成 jpg：

```bash
python3 - benchmark.log <<'EOF'
import base64, collections, re, sys
shots = collections.defaultdict(str)
for name, data in re.findall(r"IMG\|([\w-]+)\|([\w+/=]+)", open(sys.argv[1], encoding="utf-8").read()):
    shots[name] += data
for name, data in shots.items():
    open(name + ".jpg", "wb").write(base64.b64decode(data))
EOF
```

## 解读数据

- 不同机器之间的差异往往大于版本之间的差异。要判断快慢，必须填 `baseline` 同机对比，并看多次的中位数。
- v1.3.0 的参考值（无显卡的虚拟机，占单核）：窗口打开时 CPU 11–17%，最小化 3–5%；工作集约 270–310 MB；启动约 1 秒。
- 深色模式下偶尔有整行文字对比度不足，是该行正在淡出，不是颜色问题。

## 在 Linux 上预览界面

可以先用 Wine 检查布局和绑定错误（XAML 绑定在编译时不检查），减少实测次数。Wine 跑不了 ETW，显示效果也有差异，**不能代替 Windows 实测**。

仓库里没有预览工程，请在仓库外新建：引用 `DiskWatcher.App` 除 `App.xaml.cs` 以外的全部源文件，数据用 `tests/Shared/MonitorFakes.cs` 模拟，发布为自包含的 win-x64，在 Xvfb 中运行。踩过的坑：

- 用 `env -i` 启动：Ubuntu 自带的 Wine 9 带着会话环境变量启动会崩溃。最后跑通的是 WineHQ 11.0。
- 不要禁用 `mscoree`，否则 .NET 程序集无法加载。
- 缺少 Windows 字体时 WPF 会直接退出，需要用开源字体改成同名（Segoe UI、微软雅黑、图标字体等）。

## 在自己的 Windows 电脑上

以管理员身份运行 `dotnet test DiskWatcher.slnx -c Release`，否则 Windows 集成测试会被跳过。真实停启系统服务的那一项只在 GitHub Actions 的虚拟机上运行，以免影响自己的电脑。

发布后可运行 `scripts/smoke-test.ps1` 做冒烟测试。`scripts/benchmark.ps1` 会产生磁盘负载、创建虚拟硬盘并模拟键盘鼠标，请只在专用机器上运行。
