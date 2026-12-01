# 推理统计验收用例

在源码或解压后的完整交付目录运行。命令会生成临时发布版，依次验证用量、智能体归属、详情分页、原有兼容性、悬浮层和详情窗口。指定 `-ReleaseExe` 可直接检验某份成品。日志和机器可读结果保存在控制台给出的目录。

```powershell
.\scripts\TestReasoning.ps1 -ScratchDir .\work\qa
```

`-Window:$false` 适用于只运行无窗口项目。完整验收使用独立的 Windows 私有桌面和合成对话。开发者指定的工作目录应位于普通本地卷，较短路径可以兼容测试中调用的旧版 Win32 文件接口。

`tests/reasoning/Run.ps1` 单独编译测试程序并引用待测 EXE，JSONL 走成品内的解析器和归约器。磁盘回归通过正常选中会话、文件追加、行补齐和重启入口执行。各组断言、失败原因与成品 SHA-256 写入 `reasoning-checks.json`。整套结果在 `run-summary.json`。

用例中的模型与推理档位有两种证据。轮设置来自本地配置记录。回执声明来自归属于具体线程、轮次及响应标识的显式字段。后一类在合成夹具中可以提供反例和正例，服务端实际执行与内部计算预算仍需独立证据。

| 场景 | 可以重跑的检查 |
| --- | --- |
| 1　单轮单请求 | `single-and-weighted` 核对线程、轮次、响应身份、配置来源及行内用量。 |
| 2　单轮多请求 | 同组用输出量分别为 10 和 90 的两份回执验证推理占比 10%、每请求均值 5 和最大值 10。 |
| 3　连续多轮 | `hover-and-details-ownership` 检查当前轮、按轮趋势、累计列表和回执归属。`bounded-history` 跨过实时轮次和事件列表的保留上限。 |
| 4　进行中 | `single-and-weighted` 在回执到达后读取尚无结束时间的轮次。 |
| 5　取消 | `cancel-fail-retry` 分别验证收到回执前与收到回执后中止，各自保留真实状态及已经报告的用量。 |
| 6　失败和重试 | 同组覆盖无回执失败及后继请求的用量回执。`actual-and-selected-scope` 验证报告了用量的未完成响应。 |
| 7　上下文压缩 | `compression-and-unknown` 合并同一次压缩的两种记录，核对窗口下降、会话累计增长及推理占比的分母。 |
| 8　模型切换 | `actual-and-selected-scope` 核对同一轮内不同回执的模型、混合标志以及晚到的前轮回执。 |
| 9　推理档位切换 | `configuration-provenance` 分别输入普通配置内容和带外层来源标记的运行时配置变更，检验同期设置、请求级档位声明及压缩后恢复。 |
| 10　主智能体单独工作 | `owned-family-and-weighted-aggregation` 验证独立主体，并核对仅有设置证据时的回执字段覆盖。 |
| 11　主智能体及多个子智能体 | 同组独立计算主线程、子线程与合计的输入、缓存、输出和推理分子分母。 |
| 12　子智能体档位不同 | 同组提供声明不同模型与档位的孙线程回执，核对全体一致性和同轮切换的不同判据。 |
| 13　跨轮复用子智能体 | 同组核对复用子的分轮与整个会话小计。`tests/reasonagents` 的 `ReceiptsAndScope` 另验迟到的父子回执。 |
| 14　子智能体完成、关闭和恢复 | `tests/reasonagents` 的 `MultipleRounds`、`ProjectedEvidence` 分别检查已完成、已关闭和恢复运行。 |
| 15　多层父子 | `owned-family-and-weighted-aggregation` 验证二层孙线程。`tests/reasonagents` 同时覆盖父链冲突、环及缺失日志。 |
| 16　多个独立对话 | `normal-reader-restart` 使用两个真实磁盘夹具共享轮标识、响应标识和占用率，核对切换后的逐线程读数。 |
| 17　同名与切换 | 原有 `RecordedAcceptance` 接入真实合成 SQLite 目录，并在同名或行标识复用时断言推理快照与悬浮层撤回。 |
| 18　相同占用率 | 同一测试令两个对话都为 20%，随后让原环切换为 77%，验证异步读数始终来自当前确认线程。 |
| 19　重复和旧用量 | `weak-boundaries-replay` 覆盖回执与镜像交换先后、重复累计、旧累计重放，以及相同端点回执后补响应标识或出现矛盾标识。`repeated-quota-heartbeats` 追加 66,000 条相同计量心跳，再写入一份新回执。 |
| 20　缺失推理字段 | `missing-zero-mirror` 核对未知、真实零、零输出和同一回执后补字段。`hover-and-details-ownership` 验证矛盾字段在呈现层撤回。 |
| 21　请求边界未知 | `weak-boundaries-replay` 覆盖仅累计增量、无响应 ID 和无明确线程。`hover-and-details-ownership` 核对旧格式只展示用量证据。 |
| 22　监控重启和恢复 | `normal-reader-restart` 对照实时增量与重新打开文件后的读数。`incomplete-physical-line` 检查半行、撤回和补齐恢复。 |
| 23　未知日志 | `compression-and-unknown` 和 `RecordedAcceptance` 在有效读数之后插入未知事件，检查撤回、诊断与剩余可证字段。 |
| 24　客户端升级 | `TestCompatibility.ps1` 在变更宿主版本标识、控件语义及视图日志字段排列的合成夹具上执行，另行复核私有窗口的几何、焦点和点透。 |
| 25　全智能体汇总去重 | `owned-family-and-weighted-aggregation` 同时重复子指针和创建事件，加入拥有相同轮标识的无关对话，独立核对总和、均值、占比与覆盖。 |

升级场景验证夹具覆盖的能力和字段形状。真实客户端更新后的可用状态由助手的运行时探测决定。
