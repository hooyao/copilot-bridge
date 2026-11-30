# Preset test cases

Plain-language prompts + the client-side evidence that decides PASS. **No assertion
DSL** — you (the chat session) run a case and judge the client's own log. Pick a case
by the path your change touches (Gate 1); if none fits, add one that hits your path
rather than reusing a trivial task that doesn't.

Every case names: **route**, **client**, **scenario** (`ServeProcess` appsettings),
**prompt**, and **PASS evidence** (from the client's own log/transcript, per
`evidence.md`). The `Kind=ClientBehavior` tests already implement the flagship cases;
this table is the menu — including cases the CLI can and cannot drive.

Latest ids under test live in `models.md` (`claude-opus-5-5`; reviewed Codex client
identity `gpt-5.6-sol`; routed backend `gpt-6-astra` today).

---

## A. Claude Code — native `/cc`

Client `claude.exe`, scenario `Passthrough`, route `/cc`.

| Case | Prompt (essence) | Tools | PASS evidence |
| --- | --- | --- | --- |
| A1 multi-tool chain | write a file, append a canary line via a second Bash call, Read it back, report the exact second line | `Bash,Read` | transcript: turn completed; a `tool_use`→`tool_result` round-trip executed; canary in the final text. Trace: ≥2 `/v1/messages` 2xx with `tool_use` then `tool_result`. |
| A2 parallel tools | "in ONE turn, run `echo a` and `echo b` as separate Bash calls" | `Bash` | transcript shows two tool_use blocks in one assistant turn, both results consumed |
| A3 MCP tool | drive the bundled `mcp-echo-server.py` and echo a canary through it | MCP echo | the MCP tool call executed and its result reached the final answer (see `McpToolUseTests`) |
| A4 1M-context routing | a >600k-token prompt at opus with the 1M beta | none | trace: upstream carried the 1M beta / model that serves it, 2xx; turn completed |
| A6 forced first CAPI 403 | A1 through `ClaudeCode_NativeCc_OneShotCopilot403_RefreshesAndCompletesToolChain` with the Debug seam targeting `/v1/messages` | `Bash,Read` | bridge lifecycle: exactly one injected 403, `copilot_403` lease refresh/reuse, one successful auth replay, no terminal policy classification. Transcript: completed `tool_use`→`tool_result`, canary final, no visible retry exhaustion. |

> Historical Gate-1 example: the retired opus-5 profile needed a max-effort
> client case to exercise its disabled-thinking × effort clamp. Opus 5.5 rejects
> disabled thinking at every effort, so that case no longer applies. Its
> rewrite-causing rejections are checked on a captured real Claude Code request
> by `Opus55_RealClientCapture_*` and in the live contract sweep.

## B. Codex CLI — native `/codex`

Client `codex.exe` (`codex exec`), scenario `Passthrough`, route `/codex`.

| Case | Prompt (essence) | PASS evidence |
| --- | --- | --- |
| B1 multi-step tool chain | two `echo` writes then a `cat` read-back, report the exact second line (`CodexBehaviorTests.Codex_MultiStepToolChain…`) | `logs_2.sqlite`: the shell tool actually ran (output present, not `aborted`); **zero** `[ERROR] codex_core::tools::router` / `incompatible payload`. Canary in stdout. ≥2 upstream `/responses` 2xx with `function_call` + `function_call_output`. |
| B1b code-computation → custom exec | "using your code-execution tool, sum 1..100, append a canary suffix, report it" (`CodexBehaviorTests.Codex_CodeComputation_DrivesCustomExecPath…`) | biases codex toward the **custom `exec` grammar tool** (`custom_tool_call` on the wire) — the exact path the 0.4.13 exec fix guards. PASS: canary in stdout AND **zero** `incompatible payload` in `logs_2.sqlite`. Confirm from the trace that the run actually took `custom_tool_call` (codex still picks its tool per run). |
| B2 second-turn echo | a task that makes codex call a tool, get a result, then reference that prior call on the next turn | `logs_2.sqlite`: no deserialize/echo error on turn 2 (the request-side round-trip); tool ran both turns |
| B3 native-response fidelity | xhigh + detailed reasoning; call namespaced `collaboration.list_agents`, then custom `exec`, then report a canary (`Codex_XhighReasoningAndCustomExec_PreservesNativeResponse_ForVerdict`) | trace MUST show reasoning item/summary events, a namespaced `function_call` + matching output, a `custom_tool_call` + matching output, every round 2xx, and full upstream→inbound event-value equality (phase/ids/usage included, no `bridge_*`). Client stdout: completed + canary + no abort. SQLite: zero router fatals/errors. |
| B4 keepalive exceeds client idle | deterministic upstream emits `response.created`, stays silent past an isolated Codex event-idle timeout, then emits custom `exec` (`Codex_SilentResponsesTurn_SurvivesViaSharedKeepaliveDeadline_ForVerdict`) | trace: injected pings span the silence, then custom call + matching output. Client: tools complete, canary, no abort; SQLite: zero fatal/error. |
| B5 request + stream retry scopes | deterministic upstream returns one HTTP 500, then reasoning[0] + completed message[1] before a stall that the bridge ends with retryable `response.failed`, then custom `exec` (`Codex_RetryableBridgeStreamTimeout_UsesConfiguredStreamRetries_ForVerdict`) | trace: `500 → reasoning/message → response.failed → custom_tool_call → matching output`; failed `output[0]` keeps message[1]'s added id despite omitted reasoning; isolated `request_max_retries=1`, `stream_max_retries=2`. SQLite: `responses_retry 1/2`, zero fatal/error. Client commands and turn complete with canary. |
| B6 forced first CAPI 403 | code computation plus three shell commands through `Codex_OneShotCopilot403_RefreshesAndCompletesComplexToolChain_ForVerdict`, with the Debug seam targeting `/responses` | bridge lifecycle: exactly one injected 403, `copilot_403` lease refresh/reuse, one successful auth replay, no terminal policy classification. Trace/stdout/SQLite: custom-exec path when selected plus matching outputs, completed canary, no abort, zero router/dispatch fatal. |
| B7 reasoning usage accounting | two turns through `Codex_ReasoningIncluded_PreventsFalsePostSamplingCompact_ForVerdict`: turn one creates historical encrypted reasoning at low usage; turn two receives a below-limit custom `exec` response whose fallback estimate would cross the limit | deterministic upstream: zero `request_kind=compaction`, tool output echoed. Trace: raw upstream header absent, every successful inbound response has `X-Reasoning-Included=true`, custom call + matching output. Client: canary, no abort; SQLite: zero router/dispatch fatal. |
| B8 migrated version-1 auth | B1 through `Codex_MigratedVersionOne_ExchangeLeaseCompletesToolChain_ForVerdict`, staging only a copied legacy raw mirror | bridge log confirms credential version 1; trace has the complete tool round-trip; stdout has the canary and no abort; SQLite has zero router/dispatch fatal. |
| B9 version-2 direct auth | B1 through `Codex_BuiltInGitHubCliOAuth_DirectLeaseCompletesToolChain_ForVerdict`, staging a validated purpose-built, non-refreshable DPAPI-encrypted unified version-2 credential plus a legacy residual | bridge log confirms residual cleanup and direct credential version 2 with no token exchange; trace has the complete tool round-trip; stdout has the canary and no abort; SQLite has zero router/dispatch fatal. |
| B10 native context recovery | two turns through `Codex_ContextWindow400_TrimsCompactionAndCompletesToolTurn_ForVerdict`: the first pre-turn compact attempt receives Copilot's exact HTTP 400 context rejection | deterministic upstream: one rejection, then a smaller compaction retry, compact summary, custom exec output, and final canary. Trace: raw upstream 400 remains intact; Codex-facing response is one `response.failed` with `context_length_exceeded`. Client: no generic bad-request/abort; SQLite: zero router/dispatch fatal. |
| B11 updater activation post-Ready auth | B1 through `Codex_UpdaterManagedActivation_ResumesAuthAfterReadyAndCompletesToolChain_ForVerdict`, with a fake updater pipe and complete target activation context | fake updater receives a valid target `Ready`; before the client starts, the bridge must complete deferred residual cleanup + direct version-2 lease resolution. Trace/stdout/SQLite: complete tool round-trip, final canary, no abort, zero router/dispatch fatal. |
| B12 Copilot Plugin version-3 auth | B1 through `Codex_CopilotPluginVersionThree_ExchangeLeaseCompletesToolChain_ForVerdict`, staging a freshly authorized encrypted version-3 credential | startup exchanges the recorded Copilot Plugin credential (`credential_version=3`) for a Copilot bearer; trace has the complete tool round-trip; stdout has the canary and no abort; SQLite has zero router/dispatch fatal. |
| B13 custom OAuth version-4 auth | B1 through `Codex_CustomOAuthVersionFour_DirectLeaseCompletesToolChain_ForVerdict`, with the custom provider enabled and a freshly authorized encrypted version-4 credential | startup publishes the recorded custom OAuth access token directly (`credential_version=4`) with no token exchange and scopes `copilot-developer-cli` to v4 while older versions retain `vscode-chat`; trace has the complete tool round-trip; stdout has the canary and no abort; SQLite has zero router/dispatch fatal. |
| B14 custom OAuth v4 forced first CAPI 403 | B6 through `Codex_CustomOAuthVersionFour_OneShotCopilot403_RotatesAndCompletesComplexToolChain_ForVerdict`, staging a separately authorized, marker-validated, single-use refreshable version-4 credential from `COPILOT_BRIDGE_TEST_CUSTOM_RECOVERY_CREDENTIAL_SOURCE_DIRECTORY` | bridge lifecycle: one injected 403, a forced version-4 OAuth rotation through its recorded client ID, one successful direct-lease authentication replay, and no terminal policy classification. Trace/stdout/SQLite: matching tool outputs, completed canary, no abort, zero router/dispatch fatal. Never reuse the B13/installed credential source: GitHub invalidates the copied rotating token pair. |
| B15 MAI 1.1 model and effort reconciliation | `Codex_Mai11Flash_MultiStepToolChain_ProducesDispatchLogForVerdict` uses Codex 0.144.6's bundled `gpt-5.5` behavior entry under the `mai-code-1.1-flash` slug, disables deferred/plugin tools, requests `minimal` effort, and requires `apply_patch` followed by a shell read | trace: every upstream model remains `mai-code-1.1-flash`; inbound `minimal` becomes `low` while `web_search` remains in `tools[]`. Require matching custom and function call/output pairs. Client: patch and read complete, final canary present, no abort; SQLite: zero router/dispatch fatal, ERROR, or retry rows. The local catalog alias supplies client-owned tool metadata only; it does not rewrite the backend model id. |
| B16 stable message lifecycle | `Codex_CurrentClient_StableMessageLifecycle_ProducesDispatchLogForVerdict` runs current Codex with reasoning disabled, performs three separate shell calls, and ends in one visible canary message | trace: every event belonging to the final message output index uses one id from `output_item.added` through deltas/done and the terminal output; three tool calls have matching outputs. Client: canary occurs exactly once, no `item completed without a recorded start timestamp` for the message, no abort; SQLite: zero router/dispatch fatal, ERROR, or retry rows. |
| B17 standalone named output | `Codex_StandaloneNamedFunctionOutput_ContinuesToolLoop_ForVerdict` uses real Codex 0.153.3 app-server `thread/inject_items` to inject a named `function_call_output` with no `call_id`, then requires separate shell write/read calls on `gpt-5.6-sol-fast` | trace: the first request retains the standalone item with absent `call_id`, exact name/namespace/output, then later requests contain a real paired tool call/output loop. Client: injected-only canary reaches final output, no abort; SQLite: zero missing-property/router/error rows. |
| B18 GPT-5.6→Astra route | `Codex_Gpt56RoutedToAstra_ComplexToolLoop_ProducesDispatchLogForVerdict` keeps the reviewed `gpt-5.6-sol` client catalog identity at effort `none`, uses the stock route to `gpt-6-astra`, then requires code computation and separate write/append/read operations | every upstream request names `gpt-6-astra` with effort `low`; client-facing response models remain `gpt-5.6-sol`; trace contains matching custom/function call outputs across the multi-turn task. Client: exact numeric result and canary, no abort; SQLite: zero router/dispatch fatal or ERROR rows. |
| B19 Astra attached image | `CodexVisionBehaviorTests.Codex_Gpt56RoutedToAstra_AttachedImage_ProducesVisionEvidenceForVerdict` attaches a fresh PNG through native app-server `localImage`, then requires native `apply_patch` and a separate shell read | first inference contains the image; every upstream request is Astra/low; image-bearing upstream requests carry `copilot-vision-request=true`. Saved file and final client answer match the image-only six-digit code and all four shuffled color positions. Matching write/read tool outputs, completed client turn, no abort, nonempty SQLite with zero router/dispatch fatal or ERROR rows. See the manifest's `visionEvidencePath`. |
| B20 Astra image tool | `CodexVisionBehaviorTests.Codex_Gpt56RoutedToAstra_ViewImageTool_ProducesVisionEvidenceForVerdict` starts with text only, requires real `view_image` on a generated PNG, then native `apply_patch` and a separate shell read | no image in the first inference; client evidence shows actual `view_image` execution and an image-bearing continuation (including its enclosing exec output when applicable). Apply B19's routing, exact visual answer, tool-loop, and client-log checks. Prompt/filename do not reveal the expected answer. |
| B21 GPT-5 mini minimal with search | `Codex_Gpt5Mini_MinimalWithSearch_ProducesDispatchLogForVerdict` uses a test-only Codex 0.144.6 catalog alias to select exact `gpt-5-mini`, requests `minimal`, and requires `apply_patch` followed by a shell read | inbound effort is `minimal`; every upstream request retains `gpt-5-mini` and `web_search` while using `low`. Require matching custom/function call-output pairs, completed canary, no abort, and zero client-log router fatals, ERROR, or retries. The ApiContract replay `Gpt5Mini_RealCodexBytes_MinimalSearchBoundary` uses this exact-model capture and confirms low+search 200, minimal+search 400, and minimal after removing only web_search 200. |

> **codex picks its tool per run — B1b biases, it does not guarantee.** The same task
> can be serviced by a plain `function_call` shell tool (which the exec bug never
> touches) or the `custom_tool_call` grammar tool (which it does). So when verifying the
> exec fix specifically, read the bridge trace to confirm the run took the
> `custom_tool_call` path; a clean log over a `function_call`-only run does not exercise
> the fix. This is a Gate-1 consequence — the case must actually hit the path.

> **CLI vs desktop coverage.** `codex exec` (headless CLI) drives B1, B2, AND B1b — the
> real function-tool loop, the turn-2 echo, AND the custom-`exec` grammar tool (B1b's
> code-computation prompt biases codex toward `custom_tool_call`, confirmed on the trace
> by `Codex_CodeComputation_DrivesCustomExecPath_ForVerdict`). What the headless CLI does
> NOT emit is the desktop Codex app's **multi-agent** shapes: the namespaced-collaboration
> tools (`list_agents`/`spawn_agent`) and multi-agent `agent_message`. **Those are NOT
> unverifiable** — they were reproduced from real
> captured bytes and are guarded directly by the `ApiContract` captured-byte replays
> (`CodexNamespaceEchoHeadlessTests`, `CodexAgentMessageHeadlessTests`,
> `CodexCustomToolEchoHeadlessTests`). When your change touches a multi-agent shape, the
> live gate is the replay (real bytes → `/codex/responses` → assert fixed shape); custom
> `exec` and the function-tool loop are driven live by the CLI behavior cases. Never skip
> a path by calling it "desktop-only / can't be tested" — either drive it headless (exec,
> function tools) or capture its bytes and replay (collaboration, agent_message).

### Plaintext credential storage

Use `Codex_PlaintextCredential_DirectLeaseCompletesComplexToolChain_ForVerdict`
for `Authentication.EncryptCredentials=false`. It stages only a validated,
non-refreshable version-2 credential as plaintext inside an isolated bridge, then
drives JSON input creation, a computation program, execution, independent assertions,
and confirmation readback through the real Codex client. PASS requires at least four
real call/output pairs, computed sum 26 and sum of squares 204, the completed canary,
no aborted output, and zero router/dispatch fatals in the client-owned SQLite log.

## C. Claude Code → gpt (CC routed to a Codex backend)

Client `claude.exe`, scenario `CcToGpt` (promotes the `claude-opus-5.5 → gpt-5.6-sol`
location), route `/cc->gpt`. The client speaks `claude-opus-5-5`; routing rewrites it
to `gpt-5.6-sol` on the `/responses` wire.

| Case | Prompt (essence) | PASS evidence |
| --- | --- | --- |
| C1 multi-tool chain over the route | same A1 task, but through the CC→gpt route | transcript: turn completed, tools executed; trace: upstream is `gpt-5.6-sol` on `/responses`, 2xx, tool round-trip intact |
| C2 marker no-leak | any tool task through the route | **bridge trace**: the client-facing `content_block_start` events must NOT carry `bridge_tool_namespace` or `bridge_input_is_grammar_text`. Those are T3-internal markers `ClaudeCodeOutboundAdapter` scrubs on this route; if they reach the Claude client the scrub regressed. (This is the 0.4.13 leg — verify it here.) |
| C3 multimodal tool result | generate a solid-red PNG, require real Claude Code to `Read` it, then answer with exactly the observed color (`ClaudeCode_RoutedToGpt_ImageToolResult_IsUnderstood`) | transcript: actual `Read` tool_use → image tool_result → completed final answer `red`. Trace: later `function_call_output.output` contains ordered `input_image`, exact source data URL, `copilot-vision-request=true`, every upstream 2xx, and no bridge marker leak. A 200 without the transcript loop/correct color is INCONCLUSIVE. |
| C4 stream timeout → recovery request | deterministic stream stalls until bridge emits the retryable timeout; real Claude must issue a non-streaming recovery and continue Bash + Read (`ClaudeCode_RoutedToGpt_StalledAttempt_RetriesAndExecutesTools`) | startup reports isolated event/byte idle and distinct absent normal/recovery request defaults. Trace: one `upstream_timeout=stream_idle`, then `streaming=False`, tool results, no marker leak. Transcript: Bash/Read results and successful canary final. |

---

## Adding a case

When a change touches a path no case hits: add a `[Fact]` in the matching
`Headless/ClientBehavior/*BehaviorTests.cs`, driving the client on a prompt that
provably reaches the path, and record what the client-side PASS evidence is here.
Keep the prompt plain and bounded ("as soon as step N is done, stop") so the model
converges instead of re-verifying forever.
