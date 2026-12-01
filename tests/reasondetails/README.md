# 推理统计窗口复验

在 Windows 通知区域双击 CodexNearStats，或右键选「打开推理统计明细」。窗口顶部给出核实时间和本机时区。切回 Codex 后，助手会继续核实所选对话。在明细窗口前台查看的是标有时间的上次快照。

「统计概览」「请求与用量」「智能体」都可以选择会话累计或某一轮。「轮次趋势」按轮次从早到晚绘制本线程的推理 token。选择一行后点「查看本轮」，即可比较同轮的请求和参与者。请求近况首页显示最近的回报。选中表内记录，下方可滚动查看完整字段和来源，「展开字段」可以增加阅读空间。

「完整历史」提供已验证线程的独立页码。选择线程和记录类型后点「读取本页」。首次读取后可直接指定其他页码，或用「上一页」「下一页」浏览。切换线程或记录类型会清空旧页。正在查看的线程出现新来源版本时，助手会撤回已读页，等待手动重读。

## 运行专项验收

在项目目录使用 Python 3 和 Windows 自带的 .NET Framework 4.8 x64 编译器运行。

```powershell
python .\tests\reasondetails\run_details.py --out .\qa
python .\tests\reasondetails\run_details.py --release .\CodexNearStats.exe --out .\qa
```

第一条命令编译窗口源码和轻量历史页接口。第二条直接加载指定的发行程序，使用反射走同一窗体和 DTO。每次都会创建新的验收目录。输出中的 `report` 指向 `details.json`，包含程序集 SHA-256、实际显示 DPI、检查项、截图名称、退出码和私有桌面关闭结果。

检查涵盖默认空态、记录时间、近况首页、按轮延迟建表、滚动位置和选中行保持、记录原生换行与展开、按需回读、来源版本变化、关闭时取消以及迟到结果撤回。几何检查使用当前 DPI 的真实窗口，并单独模拟 200% 布局尺寸。浅色、深色和缩小后的截图均由 `PrintWindow` 绘制测试进程自己的窗体客户区。测试会核对进程和私有桌面身份。

## 使用已匿名的本地汇总

```powershell
python .\tests\reasondetails\run_details.py --release .\CodexNearStats.exe --out .\qa --snapshot .\ui-sample.json
```

`--snapshot` 接受一个已完成根轮的匿名汇总。工具只把白名单数值以及能识别的模型、档位和时间传给截图进程。真实汇总图带有「真实匿名聚合」标识。该模式验证窗口如何呈现给定的计量。正式读数的来源、关联和投影由独立的实机与协议验收验证。

| 输入成员 | 内容 |
|---|---|
| `scope`、`source`、`history_status` | 依次为 `completed_root_turn`、`owner_response_receipts`、`observed_only` |
| `verified_utc` | 含时区的 ISO 8601 核实时间 |
| `model`、`effort`、`tier` | 已知请求设置，缺失用 `null` |
| `latest` | 所选根轮主智能体最后回执的 `input`、`cached_input`、`output`、`reasoning`、`total` |
| `turn`、`agents`、`combined` | 主智能体、已归属子智能体和合计的 `requests`、`output`、`reasoning`。`agents.count` 为子智能体数量 |
| `agent_rows` | 可选的匿名数组，每项可给 `requests`、`output`、`reasoning`、`model`、`effort` |
