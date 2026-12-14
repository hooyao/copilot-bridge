# Gemini 4 Neon verification

The bridge was tested on Windows with GitHub Copilot's `vscode-chat` integrator
on December 8, 2026. The tests staged an independent credential from the
authenticated GitHub CLI and used disposable client homes, work directories,
and loopback ports.

The [client execution evidence](gemini-neon-client-evidence.md) records
selected tool events, matching IDs, terminal states, and the Codex dispatch
log verdict for the December 8 rerun.

## Real client executions

| Client | Version | Wire path | Client evidence |
| --- | --- | --- | --- |
| Claude Code | 2.1.238 | Anthropic Messages to Chat Completions | Stream-JSON showed Read, Write, and Read again with matching tool results. The scratch file contained `81` and `16031`, and the final result reported success. |
| Codex CLI | 0.174.0-alpha.17 | Responses to Chat Completions | Explicit ID completed three successful command executions, the scratch answer, and a completed turn. The client reported that it used fallback local model metadata. |
| Codex app-server | 0.174.0-alpha.17 | Responses to Chat Completions | `collaboration.list_agents` and two `functions.exec` custom calls dispatched and echoed. The scratch answer was correct and the turn completed. The matching log window had 157 events and no tool-router or payload fatal. The client logged a deprecation diagnostic for the harness's multi-agent config flag. |
| Gemini CLI | 0.72.1 | GenerateContent SSE to Interactions | The generated launcher produced native requests for Neon. The client read, wrote, and read the scratch answer, then reported success. The upstream history preserved result IDs and signed thought steps. |
| Antigravity CLI | 1.5.26 | GenerateContent SSE to Interactions | The generated launcher selected Neon through the native Gemini provider. The client reported three successful file-tool events and the correct scratch answer. |
| Pi | 1.8.0 | GenerateContent SSE to Interactions | The generated provider selected Neon on the native Gemini gateway. Client-owned events recorded read, write, edit, and readback. Follow-up requests replayed matching tool IDs and thought signatures. |

The local evidence manifests are under `tests/behavior-runs/manifests`. The
file names identify the client, model, and test purpose. Codex app-server's
manifest identifies the selected dispatch SQLite file and time window. The
app-server case uses a test-local model metadata alias to exercise the current
tool surface. The pinned official Codex version lacks a Neon resource, so
users select the exact ID explicitly.

| Case | Local manifest filename |
| --- | --- |
| Codex headless | `codex-cli-neon-multiple-tools-20261208-100011-163.json` |
| Codex app-server | `codex-app-server-neon-namespaced-tools-20261208-101734-792.json` |
| Codex app-server with summary-only and ID-only reasoning replay | `codex-app-server-neon-namespaced-tools-20261208-113256-628.json` |
| Claude Code | `claude-neon-multiple-tools-20261208-101411-372.json` |
| Gemini CLI generated config | `gemini-cli-neon-multiple-tools-20261208-100448-903.json` |
| Antigravity CLI generated config | `antigravity-neon-multiple-tools-20261208-100520-640.json` |
| Legacy Pi transport on the Windows Native AOT build | `pi-neon-multiple-tools-20261208-101833-016.json` |
| Codex native GPT regression | `codex-native-shared-pipeline-20261208-101759-944.json` |
| Gemini CLI launched with inherited API version `v1` | `gemini-cli-neon-multiple-tools-20261208-150632-545.json` |
| Antigravity CLI launched with inherited API version `v1` | `antigravity-neon-multiple-tools-20261208-150707-547.json` |
| Codex app-server after historical alias validation | `codex-app-server-neon-namespaced-tools-20261208-150738-934.json` |
| Codex CLI after historical alias validation | `codex-cli-neon-multiple-tools-20261208-150916-003.json` |
| Codex native GPT rerun | `codex-native-shared-pipeline-20261208-150816-597.json` |
| Claude Code after historical alias validation | `claude-neon-multiple-tools-20261208-150944-048.json` |
| Legacy Pi transport rerun | `pi-neon-multiple-tools-20261208-151709-280.json` |

On December 9, the standalone Windows x64 Pi executable reported version 1.8.0.
The archive `pi-windows-x64.zip` matched the release SHA-256
`0281e77aa0f6f0c7d7dbdc06dd1506595641fc33668bade8ab5e319d686ed879`.
[Pi v1.8.0 release](https://github.com/earendil-works/pi/releases/tag/v1.8.0)

The generated Copilot Bridge provider exposed 16 models in Pi's own model
listing with this account. Separate live turns selected Neon, GPT-6.2 Sol, and
Microsoft MAI Code 2 from that same provider. Each completed `read → write → edit → read`, produced
`81` and `16031`, and ended with `stop`. Neon used `/gemini/v1beta` and
replayed four signed tool calls and results to Interactions. GPT-6.2 Sol used
`/openai/responses` and replayed four calls and results to Responses. MAI Code 2
used the same route and also replayed four calls and results. The
test account had no Claude entries.

| Generated-provider case | Local manifest filename |
| --- | --- |
| Pi through native Gemini on Windows x64 Native AOT | `pi-native-gemini-4-neon-multiple-tools-20261209-030403-658.json` |
| Pi through `/openai/responses` on Windows x64 Native AOT | `pi-native-gpt-6.2-sol-multiple-tools-20261209-030324-599.json` |
| Pi with Microsoft MAI Code 2 through `/openai/responses` on Windows x64 Native AOT | `pi-native-mai-code-2-multiple-tools-20261209-030340-763.json` |
| Codex app-server through `/openai/responses` with Neon | `codex-app-server-neon-namespaced-tools-20261209-025422-328.json` |
| Codex app-server through `/openai/responses` with GPT-6.2 Sol | `codex-native-shared-pipeline-20261209-025450-098.json` |
| Codex CLI through the `/codex` compatibility path | `codex-cli-neon-multiple-tools-20261209-025613-283.json` |
| Claude Code through `/claude` with Neon | `claude-canonical-neon-multiple-tools-20261209-025644-005.json` |
| Claude Code through the `/cc` compatibility path | `claude-neon-multiple-tools-20261209-025710-520.json` |

The two canonical Codex app-server runs recorded 165 and 144 SQLite rows
respectively with zero router or dispatch fatals. Claude Code completed
read, write, and readback through both prefixes. The config process checks
covered `config cc` and its `config claude-code` alias, as well as Codex's
default and native-image configuration.

## Pi catalog verification after rebasing onto main

On December 14, 2026, Pi 1.8.0 listed 17 entries from the provider generated
by the bridge rebased onto `ff015f3` (PR #104). Every listed model ran on the
Windows x64 Native AOT build at low effort. The client logs confirmed a
successful read, write, edit, and readback with a normal terminal event. The
bridge traces matched all echoed tool result IDs to the corresponding calls.
The final scratch file had `81` and `16031` on separate lines in every model's
successful run. Neon replayed four thought signatures through Interactions.

| Model | Local manifest filename |
| --- | --- |
| `gemini-4-neon` | `pi-native-gemini-4-neon-multiple-tools-20261214-032927-198.json` |
| `gpt-5.3-codex` | `pi-native-gpt-5.3-codex-multiple-tools-20261214-033002-045.json` |
| `gpt-5.4-nano` | `pi-native-gpt-5.4-nano-multiple-tools-20261214-033041-868.json` |
| `gpt-5.6-luna` | `pi-native-gpt-5.6-luna-multiple-tools-20261214-033055-443.json` |
| `gpt-5.6-sol` | `pi-native-gpt-5.6-sol-multiple-tools-20261214-032855-598.json` |
| `gpt-5.6-sol-fast` | `pi-native-gpt-5.6-sol-fast-multiple-tools-20261214-033144-234.json` |
| `gpt-6-astra` | `pi-native-gpt-6-astra-multiple-tools-20261214-032843-282.json` |
| `gpt-6-luna` | `pi-native-gpt-6-luna-multiple-tools-20261214-032949-478.json` |
| `gpt-6-sol` | `pi-native-gpt-6-sol-multiple-tools-20261214-032939-057.json` |
| `gpt-6.1-sol` | `pi-native-gpt-6.1-sol-multiple-tools-20261214-033157-820.json` |
| `gpt-6.1-terra` | `pi-native-gpt-6.1-terra-multiple-tools-20261214-033029-495.json` |
| `gpt-6.2-astra` | `pi-native-gpt-6.2-astra-multiple-tools-20261214-033132-255.json` |
| `gpt-6.2-sol` | `pi-native-gpt-6.2-sol-multiple-tools-20261214-032802-531.json` |
| `gpt-6.3-astra` | `pi-native-gpt-6.3-astra-multiple-tools-20261214-033015-038.json` |
| `mai-code-1.1-flash` | `pi-native-mai-code-1.1-flash-multiple-tools-20261214-033051-251.json` |
| `mai-code-2` | `pi-native-mai-code-2-multiple-tools-20261214-033112-737.json` |
| `mai-code-2-flash` | `pi-native-mai-code-2-flash-multiple-tools-20261214-032826-715.json` |

GPT-6.2 Astra recovered from an initial file-not-found result and completed
within the same turn. MAI Code 1.1 Flash replayed all four tool results but
wrote an incorrect product on its first run. A second run on the same build
wrote the correct answer and verified both lines. Its first-run manifest is
`pi-native-mai-code-1.1-flash-multiple-tools-20261214-032813-399.json`.

The test subscription did not expose Claude models, so Pi through native
Anthropic Messages remains unverified. The generated catalog uses the signed-in
account's entitlements, and offline tests cover Claude discovery and routing.

To repeat the full matrix, set `COPILOT_BRIDGE_TEST_PI_MODELS_FILE` to a
`pi-models.json` artifact captured by a Pi behavior run. This file selects
the cases. Each case runs `config pi` again against the live account.

## Build and regression evidence

- The non-integration suite passed 2,108 tests. Deliberately breaking exact
  Neon routing, tool/text ordering, Gemini signature replay, configuration
  provider selection, and the Pi model guard produced the expected contract
  failures. The tests passed again with the production behavior restored.
- A real Gemini CLI run returned 404 with the original launcher and an inherited
  `GOOGLE_GENAI_API_VERSION=v1`. Both updated launchers used the `v1beta`
  endpoint, completed three native file operations, and wrote `81` and
  `16031`. Each upstream request named `gemini-4-neon`.
- Four historical tool collision cases failed against the original Chat builder
  and passed after the alias validation change. They cover function and custom
  calls colliding with advertised tools or with other historical calls. Codex
  app-server still executed and replayed `collaboration.list_agents` and two
  `functions.exec` calls. Its SQLite window contained 146 rows with zero router
  fatals.
- Seven live contract and Codex application-server scenarios passed. Native
  Codex to GPT-6.2 Sol completed the same local tool chain using Copilot
  Responses. Its selected SQLite window contained 139 rows with zero
  tool-router fatals.
- Windows x64 Native AOT published both `copilot-bridge.exe` (15,693,824
  bytes) and `copilot-updater.exe` (5,040,128 bytes). The published bridge
  passed real Gemini model discovery, count and buffered generation requests,
  plus the real Pi tool chain.
- **Native Claude model support: UNVERIFIED.** The project's Copilot test
  account no longer has access to Claude models. Its model list contained no
  Claude IDs, and direct Messages requests for Opus 5.5, Sonnet 4.6, and
  Haiku 4.5 each returned `400 model_not_supported`. The change was approved
  for closure with this limitation recorded. Claude Code to Neon passed its
  live tool-use test.
- The native Claude Code keepalive fixture used the real client with a
  deterministic Anthropic Messages server. The client executed Bash and Read,
  returned both tool results without errors, and completed after four minutes
  of upstream silence. The trace recorded 15 injected keepalives. Its manifest
  is `cc-native-keepalive-survives-silence-20261208-102207-140.json`.

To rerun the five-client matrix on Windows, point `CODEX_EXE` and `CLAUDE_EXE`
to the reviewed binaries, and set `COPILOT_BRIDGE_TEST_CODEX_VERSION` to the
pinned Codex version above. Set `COPILOT_BRIDGE_TEST_GEMINI_ENTRY` to the
reviewed Gemini CLI JavaScript entry point, `COPILOT_BRIDGE_TEST_AGY_EXE` to
Antigravity CLI, and `COPILOT_BRIDGE_TEST_PI_EXE` to Pi. Authenticate the
GitHub CLI with an account that can access Neon. This run includes the native
Codex GPT baseline.

```powershell
dotnet test tests/CopilotBridge.Playground --filter '(FullyQualifiedName~GeminiNeonBehaviorTests|FullyQualifiedName~NeonTranslatedClientBehaviorTests|FullyQualifiedName~PiNeonBehaviorTests)&DisplayName!~claude-opus-5-5'
```

To rerun the native Claude baseline with a reviewed disposable Copilot Plugin login,
set `COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY` to its directory.
For a purpose-built GitHub CLI OAuth test credential, the runner accepts
`COPILOT_BRIDGE_TEST_DIRECT_CREDENTIAL_SOURCE_DIRECTORY`.

```powershell
dotnet test tests/CopilotBridge.Playground --filter 'FullyQualifiedName~Claude_Code_Neon_and_native_baseline'
```

## Protocol limits

- Chat Completions accepted `low`, `medium`, `high`, `xhigh`, and an omitted
  effort. It rejected `none`, `minimal`, `max`, and `ultra`. Claude Code and
  Codex expose supported text and local-tool semantics on this route. The
  captured tool replays succeeded without sending Chat reasoning state across
  these translated edges. Pi now replays Neon thought signatures through the
  native Gemini protocol.
- Translated Chat requests carry complete text and tool history. Neon rejects
  Responses conversation references, server-side persistence, and background
  execution. The tested Codex defaults `context: all_turns` and `summary: auto`
  work with full history and effort. This path has no separate reasoning
  summary output. Claude Code's adaptive reasoning and keep-all thinking
  defaults are accepted. Explicit unsupported reasoning preferences and
  context edits receive a client-format 400.
- Translated Claude Code and Codex requests pass `temperature` and `top_p`.
  Explicit unsupported sampling controls such as `top_k` receive a client-format
  400. A live custom-stop probe truncated the text but returned the same
  `finish_reason: stop` as an ordinary completion, with no matched sequence.
  The translated routes reject custom stop sequences since they cannot report
  the requested termination accurately. On a content filter or token cap,
  Claude Code receives refusal or max-tokens termination. Codex receives an
  incomplete response with the matching cause. Partial tool calls are withheld.
- Codex additional tool declarations become ordinary Chat function schemas.
  Namespace names are preserved at the Responses edge. Custom tools receive
  raw input text after the bridge unwraps the Chat function input. Optional
  Responses-hosted search and image generation tools are omitted from the
  Neon tool list. Forced unsupported tool choices or unrepresentable history
  items return a client-format error. Responses-specific cache keys and usage
  tiers have no equivalent on this path.
- The translated Claude Code and Codex paths reject explicit structured output.
  A live Chat probe accepted an OpenAI JSON Schema request but returned a scalar
  where the schema required an object. A separate probe returned two calls
  despite `parallel_tool_calls: false`, so the bridge validates that constraint
  before translating output tool calls.
- Google's Interactions backend accepted stateless replay of two function
  results when the original thought was included. It rejected the same
  history without the thought signature. Its tool-turn terminal status is
  `requires_action`, which maps to the Gemini candidate's normal tool-bearing
  finish. Adding only `generation_config.top_k` to a captured full Gemini CLI
  request reproduced the gateway rejection, so the bridge omits the CLI's
  stock `topK: 64` value and rejects explicit alternatives.
- Native Gemini supports automatic function calling and plain-text generation.
  Explicit unsupported function restrictions, generation controls, and output
  schemas receive a client-format 400. Generation and token counting reject
  cached-content resource references and custom safety settings.
- Native Gemini maps `includeThoughts` to Interactions `thinking_summaries`.
  Live probes confirmed that `auto` returns summary text and `none` preserves
  the signature without summary text. The adapter returns enabled summaries as
  Gemini thought parts and leaves the signature on the following replayable
  output part.
- A live two-token Interactions probe reported `incomplete` without a cause
  in both buffered and streaming modes. The bridge returns Gemini's
  `OTHER` finish reason when the provider omits the cause. Explicit token-limit
  and content-filter reasons become `MAX_TOKENS` and `SAFETY` respectively.
- Gemini tool-schema translation normalizes type enums only at schema positions.
  Examples, defaults, and other instance data retain their exact values.
  Claude tool schemas retain additional root keywords on the Neon path, while
  the existing native wire projection passes its frozen byte-equality tests.
- Explicit `strict: false` is forwarded on translated Chat tool definitions.
  Copilot accepted both strict flag values in targeted requests. The successful
  responses alone do not demonstrate enforcement, so the translated path
  rejects `strict: true` with a client-format 400. Native Gemini function
  declarations support blocking tools with one input schema format. Non-blocking
  behavior, output schemas, and competing input schemas receive a client-format
  400.

The final fidelity rerun exercised Gemini CLI, Antigravity CLI, Claude Code,
Codex CLI, Codex app-server, and the native Codex GPT baseline. The Gemini and
Antigravity runs received thought summaries from Copilot and completed their
tool tasks. The Claude Code trace retained `additionalProperties` in local
tool schemas. The Codex app-server manifest
`codex-app-server-neon-namespaced-tools-20261208-135324-560.json` points to 158
dispatch-log events with no tool-router fatal.

The sampling and termination rerun passed the same six client scenarios.
Codex app-server's latest replay, `codex-app-server-neon-namespaced-tools-20261208-142022-540.json`,
contained 159 dispatch-log events and no tool-router fatal. The native Gemini
API contract also exercised buffered and streamed two-token limits against
live Copilot and confirmed that neither response was reported as a normal
stop or exposed a provider continuation token.

The strict-tool rerun also passed the six live client scenarios. Codex CLI
and app-server preserved their explicit `strict: false` declarations on the
Chat wire. The app-server run
`codex-app-server-neon-namespaced-tools-20261208-144504-697.json` had 193
dispatch-log events and no tool-router fatal. Both Google clients completed
their tool tasks with the validated native function-declaration shape.
- Native Gemini model discovery comes from the active Copilot account. Its
  `countTokens` method counts the supported prompt projected into Copilot's
  Anthropic counting input. Token usage emitted by generation is authoritative
  for the Interactions turn. The paired request returned 26 tokens for a
  simple count, 96 for the tool-rich Gemini count, 98 prompt tokens on
  Interactions generation, and 103 for Claude's count request with the same
  content in its native request shape.
- Native Gemini support covers text and local function tools. The bridge's
  configuration command for Antigravity targets the CLI (`agy`). Google's
  desktop app sends API-key requests directly to the public Gemini endpoint.
  [Antigravity model documentation](https://antigravity.google/docs/models/)
