# How CodexNearStats counts usage

Usage is attributed using observed thread, turn, and response identifiers. A recorded zero is displayed as 0. A missing field is displayed as `—`. For an ongoing turn, the figures cover the usage records available so far.

| Metric | Source or calculation |
| --- | --- |
| Current context | The most recent trustworthy context snapshot and effective window capacity are checked against the native ring. After compaction, the monitor waits for a comparable snapshot. |
| Context breakdown | Messages, rules, tools, and summaries are classified from visible records. Each estimate is based on visible UTF-8 bytes divided by four, rounded up. Category percentages use the quantifiable portion as their denominator. |
| One request | Modern `token_usage_record` entries link a thread, turn, and response ID to a usage vector. The monitor reconciles cumulative counters and compatibility snapshots to avoid double-counting. |
| Turns and sessions | Each scope has its own boundary. One user turn can include multiple model requests, tool calls, and subsequent reasoning. A usage record can also report spending on an interrupted response. |
| Reasoning share | Total reasoning tokens divided by total output tokens over the same observations. Non-reasoning output is output minus reasoning and can include tool calls. |
| Mean and peak reasoning | Both use identifiable responses that have a reasoning count. If none qualify, both values are shown as unknown. |
| Cache hit rate | Total cached input tokens divided by total input tokens for the same scope. Uncached input is input minus cached input. |
| Agent usage | Parent IDs and explicit activity records establish relationships. Root-turn or equivalent evidence ties a reused child's work to a particular turn. Closed agents retain their attributable usage. Missing or late records affect coverage. |
| Model, effort, and speed | The monitor labels thread settings, turn selections, recorded request settings, and declarations on local response records separately. For example, a thread tier of `default` is shown as Standard at the thread level. The tier of an individual request can still be unknown. |

Logs can omit failed attempts, request start times, and provider execution details. Where request boundaries are uncertain, the monitor shows usage events. A selected effort level, a reasoning summary, or a token count cannot establish the server's internal budget or the quality of the answer.

Development of the 1.2 series used the public OpenAI Codex implementation at `rust-v0.171.0-alpha.13.2` as a reference. At runtime, the monitor checks the actual window and records for compatibility. [Protocol definitions](https://github.com/openai/codex/blob/rust-v0.171.0-alpha.13.2/codex-rs/protocol/src/protocol.rs) · [Upstream usage tests](https://github.com/openai/codex/blob/rust-v0.171.0-alpha.13.2/codex-rs/core/tests/suite/token_usage_rollout.rs)
