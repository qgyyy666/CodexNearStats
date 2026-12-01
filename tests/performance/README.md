# 可选性能复验

这些工具测量 CodexNearStats 的资源占用。日常运行和安装无需 Python 或这些脚本。会话相关输出限于计数与验证状态。发布件审查另记录版本、校验值及直接 API 引用。

## 合成会话对照

在 Windows x64 上使用 Python、pywin32 和 .NET Framework 4.x 的 x64 C# 编译器。将两版的 EXE 放到不同目录，并在项目根目录运行以下示例。输出 JSON 所在目录需可写。

~~~powershell
$oldExe = 'D:\测试\1.1.1\CodexNearStats.exe'
$newExe = 'D:\测试\1.2.0\CodexNearStats.exe'
python .\tests\performance\replay.py --baseline $oldExe --candidate $newExe --rounds 3 --out .\paired.json
~~~

每次测量都会新建一个独立探针进程，由它加载指定发布程序集，直接调用正式会话读取、悬停读数和明细投影。探针只计自己的资源，只接收测试生成的人工会话目录。生产助手的入口、真实会话目录、桌面窗口和输入设备都不参与。人工输入由单独的写入器追加。每轮结束检查输入文件内容、预期修改时间和目录树。

默认测单线程和八子线程。可用参数指定单项，其他边界场景使用以下名称。

| 参数 | 工作量 |
| --- | --- |
| --scenario overflow | 主线程与 17 个有归属证据的子线程，核对超出 16 个常驻增量游标的冷文件 |
| --scenario catalog | 所选主线程及 1,024 个独立会话文件 |
| --scenario stream | 每 200 毫秒追加一次，主线程 24 次、八个子线程各 3 次 |

## 发布件导入表

使用 PowerShell 7 可离线读取主程序 PE/CLI 元数据，比较两版的直接原生导入、托管依赖、网络及输入控制 API 引用。

~~~powershell
.\tests\performance\audit_release.ps1 -Baseline $oldExe -Candidate $newExe -Out .\assembly-audit.json
~~~

上述回放仅处理测试临时目录中的人工输入。
