<p align="right"><strong>简体中文</strong> · <a href="https://github.com/qgyyy666/CodexNearStats/blob/main/README.en.md" lang="en">English</a></p>

<h1 align="center">CodexNearStats</h1>

<p align="center"><strong>无需修改 Codex 客户端，在输入框旁查看 Token 用量。</strong><br>
悬停看本轮推理、剩余上下文和缓存命中率，切换对话时自动跟随。</p>

<p align="center"><a href="https://github.com/qgyyy666/CodexNearStats/releases/latest"><strong>下载 Windows x64 版</strong></a> &nbsp;·&nbsp; <a href="https://github.com/qgyyy666/CodexNearStats/releases">发行记录</a> &nbsp;·&nbsp; <a href="LICENSE">MIT 许可证</a></p>

<p align="center"><a href="docs/images/hover-light.png"><img src="docs/images/hover-light.png" width="830" alt="Codex 输入区位置示意和助手绘制的悬停卡。将鼠标移到原生圆环旁的三条竖线上，即可查看当前对话用量。"></a></p>

*输入区为位置示意，统计卡由程序使用合成数据绘制。6 次有用量回执的请求合计产生 12,384 个推理 Token，占 17,650 个输出 Token 的 70.2%。*

## 为什么无需给 Codex 打补丁

**图标和悬停卡都由助手自己的 Windows 进程绘制。** 助手用 Windows UI Automation 定位输入区，核对当前对话后只读访问本地记录。整个过程无需修改 Codex 的程序文件或配置，也无需注入进程或代理模型请求。鼠标点击可以穿过浮层，键盘焦点留在 Codex。

| 操作 | CodexNearStats | 直接改写客户端资源的内嵌补丁 |
| --- | --- | --- |
| 安装 | 助手在独立目录运行，使用普通用户权限。 | 把统计界面写入客户端资源，例如 `app.asar`。 |
| Codex 更新 | 照常升级，无需重打补丁。助手复查窗口和日志，兼容即可继续工作。 | 更新可能替换已修改的资源，需要重新核对或应用补丁。 |
| 停用 | 退出助手即可，对话继续运行。 | 要恢复官方文件，需要撤销相应的资源改动。 |

助手离线运行，无需 API Key，也没有额外模型调用或遥测。遇到无法确认的对话，会撤下旧数字。找不到安全位置或无法核实点击穿透时，浮层会自动收起。

## 快速开始

需要 **Windows x64、.NET Framework 4.8** 和已安装的官方 Codex 桌面应用。

1. 在发行页下载名称以 `-windows-x64.zip` 结尾的文件，并完整解压。
2. 打开 Codex，进入一段已产生本地用量记录的对话，再双击 `CodexNearStats.exe`。
3. 在原生上下文圆环旁的**三条竖线**上停留约 ¼ 秒即可展开。要追查某一轮或某一次请求，双击 **Windows 通知区域的 CodexNearStats 图标**。

<details>
<summary>随 Codex 启动、检查状态与卸载</summary>

在解压目录用普通用户的 PowerShell 运行 `.\Install.ps1`，即可登记随 Codex 启动的任务。脚本会返回安装位置，新装优先使用可写的 `D:\APP\CodexNearStats`，也支持 `%LOCALAPPDATA%\Programs\CodexNearStats`。

在安装目录运行 `.\scripts\Status.ps1` 查看状态，或用 `.\CodexNearStats.exe --details` 打开明细。临时退出使用 `.\CodexNearStats.exe --stop`。卸载已安装版本使用 `.\Remove.ps1`，加 `-RemoveDiagnostics` 可同时清除助手自己的诊断文件。便携模式退出后即可删除解压目录。

</details>

## 从一轮任务追到每次请求

在托盘明细的**轮次趋势**页，每根柱代表一轮，“×”表示缺少读数。双击图表下方的某一行，打开该轮概览。再切到**请求与用量**或**智能体**，即可查看这轮包含的请求和各智能体的用量。

<p align="center"><a href="docs/images/turn-trend-dark.png"><img src="docs/images/turn-trend-dark.png" width="830" alt="深色轮次趋势窗口，显示合成对话中各轮的推理量、缺失读数和所选轮次。"></a></p>

| 读数 | 如何理解 |
| --- | --- |
| 推理与请求 | 推理 Token 已包含在输出中。一轮可有多次请求。只有能关联独立响应的用量回执才计入请求数，仅能核实用量变化时列为“用量事件”。 |
| 上下文与缓存 | 上下文反映最近可核实的窗口快照，可见构成用 `≈` 标记估算。累计缓存命中率为**合计命中输入 ÷ 合计输入**。 |
| 模型与智能体 | 模型、推理档和速度均标明证据来自哪一层设置或回执。子智能体按明确的父子关系和轮次归属汇总。缺失字段显示为 `—`。 |

构成估算在内存中处理日志中可见的内容。服务器内部推理预算无法从这些记录独立验证。[统计口径与数据边界](docs/metrics.md)

<details>
<summary>从源码构建、测试和打包</summary>

在 Windows x64 的 PowerShell 中从仓库根目录运行。构建使用 .NET Framework 的 x64 C# 编译器和 Windows UI Automation 类型库，完整回归另需 Python 3。

```powershell
.\scripts\Build.ps1
.\scripts\TestReasoning.ps1 -ReleaseExe .\CodexNearStats.exe -Window
.\scripts\Package.ps1 -SkipBuild
```

测试使用合成会话和隔离的 Windows 测试桌面。[查看测试场景](https://github.com/qgyyy666/CodexNearStats/blob/main/tests/reasoning/README.md)

</details>

项目自有代码采用 MIT 许可证。随包提供的 Zstandard 保留上游的 BSD 许可和组件声明。[MIT](LICENSE) · [Zstandard 许可证](vendor/zstd/LICENSE) · [第三方声明](vendor/zstd/NOTICE.txt)
