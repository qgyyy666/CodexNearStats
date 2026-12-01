<p align="right"><a href="README.md" lang="zh-CN">简体中文</a> · <strong>English</strong></p>

<h1 align="center">CodexNearStats</h1>

<p align="center"><strong>See token usage beside the Codex message box without patching the client.</strong><br>
Hover to see reasoning tokens for the current turn, remaining context, and the cache hit rate. The figures follow the selected chat.</p>

<p align="center"><a href="https://github.com/qgyyy666/CodexNearStats/releases/latest"><strong>Download for Windows x64</strong></a> &nbsp;·&nbsp; <a href="https://github.com/qgyyy666/CodexNearStats/releases">Releases</a> &nbsp;·&nbsp; <a href="LICENSE">MIT license</a></p>

<p align="center"><a href="docs/images/hover-light.png"><img src="docs/images/hover-light.png" width="830" alt="Diagram of the Codex message box and the app-rendered hover card. Hover over the three bars beside the native context ring to see usage for the selected chat."></a></p>

*The message box is illustrated. The app rendered the card from synthetic data. Its six recorded responses account for 12,384 reasoning tokens, or 70.2% of the 17,650 output tokens. The app's interface is currently in Chinese.*

## Why no Codex patch is needed

**The icon and hover card belong to a separate Windows process.** The monitor uses Windows UI Automation to locate the message box, verifies the selected chat, and reads its local records. This requires no changes to Codex files or settings, no process injection, and no request proxy. Clicks pass through the overlay and keyboard focus stays in Codex.

| Action | CodexNearStats | A patch that rewrites client resources |
| --- | --- | --- |
| Install | Runs from its own directory with standard user permissions. | Adds the stats UI to client resources such as `app.asar`. |
| Update Codex | Update as usual. The monitor rechecks the window and logs, with no patch to reapply. | An update may replace modified resources, requiring the patch to be checked or reapplied. |
| Stop using it | Quit the monitor. The chat keeps running. | Restoring the original client files requires undoing the resource changes. |

The monitor runs offline, with no API key, extra model calls, or telemetry. It clears previous figures when it cannot identify the selected chat. It hides the overlay if it cannot verify a safe position or confirm that clicks pass through.

## Quick start

Requires **Windows x64, .NET Framework 4.8**, and the official Codex desktop app.

1. On the release page, download the asset ending in `-windows-x64.zip` and extract the entire archive.
2. Open a chat in Codex that already has local usage records, then run `CodexNearStats.exe`.
3. Hover over the **three bars beside the native context ring** for about ¼ second. To inspect a turn or an individual request, double-click the **CodexNearStats icon in the Windows notification area**.

<details>
<summary>Start with Codex, check status, or uninstall</summary>

From the extracted directory, run `.\Install.ps1` in a non-elevated PowerShell to register the Codex activation task. The script reports the installation path. A new installation prefers a writable `D:\APP\CodexNearStats` and also supports `%LOCALAPPDATA%\Programs\CodexNearStats`.

From the installed directory, use `.\scripts\Status.ps1` to check status, `.\CodexNearStats.exe --details` to open the details window, or `.\CodexNearStats.exe --stop` to quit. Run `.\Remove.ps1` there to uninstall. Add `-RemoveDiagnostics` to remove the monitor's diagnostic files. For a portable copy, quit the app and delete the extracted folder.

</details>

## Trace a turn down to its requests

In the tray window, open **轮次趋势** (Turn trends). Each bar represents one turn, and an × marks a missing measurement. Double-click a row beneath the chart to open that turn’s overview, then switch to **请求与用量** (Requests and usage) or **智能体** (Agents) to see the individual requests and each agent’s usage.

<p align="center"><a href="docs/images/turn-trend-dark.png"><img src="docs/images/turn-trend-dark.png" width="830" alt="The dark turn-history view shows reasoning usage by turn, gaps in the synthetic measurements, and the selected turn."></a></p>

| Metric | How to read it |
| --- | --- |
| Reasoning and requests | Output tokens already include reasoning tokens. A turn can contain several requests. Only usage tied to an identifiable response counts as a request. If the log establishes only a change in usage, the monitor labels it a usage event. |
| Context and cache | Context comes from the latest verifiable window snapshot. `≈` marks estimates of visible content. The cumulative cache hit rate is **total cached input ÷ total input**. |
| Models and agents | Model, reasoning effort, and speed labels show which setting or response record supplied the value. A child agent contributes only when its parent and turn can be established. A `—` marks missing data. |

Visible log content is processed in memory to estimate the context breakdown. These records cannot independently verify the server's internal reasoning budget. [Metric definitions and data limits](docs/metrics.en.md)

<details>
<summary>Build, test, and package from source</summary>

Run these commands from the repository root in PowerShell on Windows x64. The build uses the .NET Framework x64 C# compiler and the Windows UI Automation type library. The full test suite also requires Python 3.

```powershell
.\scripts\Build.ps1
.\scripts\TestReasoning.ps1 -ReleaseExe .\CodexNearStats.exe -Window
.\scripts\Package.ps1 -SkipBuild
```

Tests use synthetic sessions and isolated Windows desktops. [Test scenarios (Chinese)](https://github.com/qgyyy666/CodexNearStats/blob/main/tests/reasoning/README.md)

</details>

The project's own code uses the MIT license. The bundled Zstandard library retains its upstream BSD license and component notices. [MIT](LICENSE) · [Zstandard license](vendor/zstd/LICENSE) · [Third-party notices](vendor/zstd/NOTICE.txt)
