# CodexNearStats

Windows 上的 Codex 桌面对话用量助手。将鼠标停在原生上下文圆环旁的三条竖线上，就能看到**当前对话**用了多少上下文、本轮产生了多少推理 Token，以及缓存命中情况。切换对话后，助手会重新核对归属。需要逐轮、逐请求或逐智能体查看时，从 Windows 通知区域打开明细窗口。

An independent, offline Windows companion for Codex Desktop. Hover beside the native context ring for local token and reasoning statistics. Open the tray window to inspect turns, usage receipts, and agent activity.

<img src="docs/images/hover-light.png" width="360" alt="使用合成用量绘制的悬停卡，含本轮推理、上下文和缓存统计">

*界面示例使用合成数据。*

## 开始使用

1. 从 [GitHub Releases](https://github.com/qgyyy666/CodexNearStats/releases/latest) 下载 Windows x64 发行包，完整解压到自己的本地文件夹。
2. 打开 Codex 桌面客户端，进入一段已经产生本地用量记录的对话，再双击解压目录中的 `CodexNearStats.exe`。
3. 鼠标在圆环旁的三条竖线上停留约四分之一秒即可展开，移开后收起。浮层可点击穿透，打字和点击继续交给下方的 Codex 窗口。
4. 双击 Windows 通知区域的 **CodexNearStats**，或从它的右键菜单选择 **打开推理统计明细**。窗口显示统计概览、轮次趋势、请求与用量、智能体及完整历史。

运行环境为 Windows x64、.NET Framework 4.8、当前用户安装的官方 Codex 桌面应用，以及该对话的本地会话记录。仅有远端记录的对话可能无法确认归属。日常运行使用系统组件与随包提供的 Zstandard 解码库。

### 随 Codex 启动与卸载

便携模式可直接启动。希望下次打开 Codex 时自动显示，可在解压目录用普通用户的 PowerShell 运行安装脚本。

```powershell
.\Install.ps1
```

脚本为当前用户登记 Codex 应用激活事件，并输出实际安装目录。新装优先使用可写的 `D:\APP\CodexNearStats`，也支持 `%LOCALAPPDATA%\Programs\CodexNearStats`。日常仍从原入口启动 Codex。可在已安装版本目录查看助手状态或从命令行打开明细。

```powershell
.\scripts\Status.ps1
.\CodexNearStats.exe --details
```

暂时退出可运行 `.\CodexNearStats.exe --stop`。使用过安装脚本时，从**已安装版本目录**运行 `.\Remove.ps1`，也可加 `-RemoveDiagnostics` 清理助手自己的诊断文件。便携模式退出后即可删除解压目录。

## 能看到什么

| 查看范围 | 指标 |
| --- | --- |
| 当前上下文 | 原生圆环读数、最近可核实的已用与可用 Token、有效容量、压缩次数和可见内容构成估算 |
| 模型与推理 | 线程选择、轮次设置、日志明示的请求控制及其来源，支持混合或未知状态 |
| 一轮任务 | 推理、输出、非推理输出、推理占比、已回报请求数、单请求均值和峰值 |
| 一次请求 | 能关联到该线程和响应的用量回执，按时间查看。旧格式只能证明一次用量变化时显示为“用量事件” |
| 多智能体 | 有可靠父子与根轮关联的主、子智能体独立用量、执行状态和已观测合计 |
| 会话累计 | 输入、输出、其中的推理、缓存命中和未命中输入，以及按输入量加权的缓存命中率 |

推理 Token 已包含在输出中，缓存命中 Token 已包含在输入中。上下文分类带有估算标记。服务器未公开的实际推理预算、完整系统提示和未记录的请求边界会保留为未知。推理 Token 用来比较已记录的资源投入，回答质量需要结合具体任务判断。[统计口径与可观测边界](docs/metrics.md)

<img src="docs/images/turn-trend-dark.png" width="600" alt="使用合成轮次记录显示的深色推理趋势明细窗口">

## 只读与兼容性

助手作为独立进程运行。它通过 Windows UI Automation 核对前台窗口、输入区和圆环，通过本机视图事件、线程目录和共享只读文件句柄核对当前线程，再增量读取关联日志。计算可见构成时，会在内存中处理日志已有的内容；诊断文件仅保存时间、版本、受影响区域和固定状态码。运行时离线，无遥测和模型调用。

客户端更新后会重新检测这些能力，版本号用于身份核对和诊断。线程不确定时先撤下旧数字，位置或点透无法核实时隐藏图标，缺少的计量字段显示为“—”。新对话尚无圆环、Codex 失焦或最小化时，图标也会暂时收起。

## 从源码构建

在 Windows x64 的 PowerShell 中运行。构建脚本使用系统的 .NET Framework x64 C# 编译器和 Windows UI Automation 类型库。

```powershell
.\scripts\Build.ps1
.\scripts\TestReasoning.ps1 -ReleaseExe .\CodexNearStats.exe -Window
.\scripts\Package.ps1 -SkipBuild
```

完整回归另需 Python 3，使用合成会话和隔离的 Windows 测试桌面。`src/core` 负责读取与计量，`src/nearby` 负责窗口、线程归属和浮层，`src/host` 负责生命周期、托盘和明细窗口。构建及打包产物保留在本地。[测试场景](https://github.com/qgyyy666/CodexNearStats/blob/v1.2.0/tests/reasoning/README.md)

## 许可证

项目自有代码使用 MIT 许可证。发行包附带的 Zstandard 1.6.0 保留上游的 BSD 许可证及组件声明。[MIT 许可证](LICENSE) · [Zstandard 许可证](vendor/zstd/LICENSE) · [第三方声明与来源](vendor/zstd/NOTICE.txt)
