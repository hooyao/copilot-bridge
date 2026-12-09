## Context

`main` at `69eafdb` recognizes the `gemini-` prefix as a potential Chat Completions route. There is no Chat Completions strategy and the route planner currently looks for an Anthropic profile on this path. Codex and Claude Code already share an Anthropic-shaped IR and client-specific response adapters. The new routes can reuse the authenticated Copilot transport.

### Evidence from December 8, 2026

All live Copilot probes used the account's existing GitHub CLI OAuth login with the bridge's VS Code integration headers. The saved bridge credential reported that it could not refresh.

| Surface | Observation |
| --- | --- |
| `GET /models` | One Google row, `gemini-4-neon`. Advertises `/chat/completions` and `/interactions`, tool calling, parallel tools, vision, streaming, and context/prompt/output limits of 1,048,576 / 983,040 / 65,536. Discovery limits and feature flags need independent confirmation before they drive client behavior. |
| `POST /chat/completions` | Text and streaming function calls returned 200. The follow-up returned the tool's value both with the complete assistant message and with a canonical call without its opaque reasoning field. This proves one replay shape for one tool turn. |
| Chat effort | `low`, `medium`, `high`, and `xhigh` returned 200. `none`, `minimal`, `max`, and `ultra` returned 400 `invalid_reasoning_effort` with the four accepted values. |
| Chat streaming | The tested tool stream sent an indexed tool delta, a `tool_calls` finish, and `[DONE]`. A text stream included usage on choice-bearing chunks, including the final chunk, even with `stream_options.include_usage`. |
| `POST /interactions` | Text and streaming function calls returned 200. The stream contained `interaction.created`, `interaction.status_update`, indexed thought and function `step.start/delta/stop`, `interaction.completed`, and a gateway `[DONE]`. Multi-turn stateless signature replay remains a gate. |
| Alternate CAPI surfaces | `/responses` returned 400 `unsupported_api_for_model`. `/v1/messages` returned 400 `no_available_model_endpoints`. Both tested native `generateContent` URLs returned 404. An Anthropic-shaped `/v1/messages/count_tokens` smoke returned 200. Its count fidelity and tool-rich behavior remain unverified. |

Gemini CLI release `v0.72.1` selects gateway auth when `GOOGLE_GEMINI_BASE_URL` is set. Its gateway constructs `GoogleGenAI` and wraps `googleGenAI.models`, whose client calls include `generateContent`, streaming generation, and `countTokens`. Pi release `v1.8.0` documents custom `openai-completions` providers and implements Copilot `reasoning_opaque` replay. The installed Pi was `1.5.2`, so its behavior requires independent verification. [Gemini gateway source](https://github.com/google-gemini/gemini-cli/blob/v0.72.1/packages/core/src/core/contentGenerator.ts) [Gemini configuration](https://github.com/google-gemini/gemini-cli/blob/v0.72.1/docs/reference/configuration.md) [Pi model configuration](https://github.com/earendil-works/pi/blob/v1.8.0/packages/coding-agent/docs/models-configuration.md) [Pi reasoning replay](https://github.com/earendil-works/pi/blob/v1.8.0/packages/ai/src/api/openai-completions-reasoning.ts)

The pinned Gemini CLI `0.72.1` headless process failed with "Invalid auth method selected" when provided only the endpoint and placeholder in its environment. Setting `security.auth.selectedType` to `gemini-api-key` in its isolated user settings directed the unmodified CLI to `/v1beta/models/gemini-4-neon:streamGenerateContent` and produced a native function response on the next request. Antigravity CLI `1.5.26` reached the same API operation with a process-scoped endpoint and `--settings` selecting `modelProvider: "gemini"`. Its function declarations use `parametersJsonSchema`, including case-sensitive argument names. Those captures used a local test server.

The pinned Pi `1.8.0` test process sent `/chat/completions` with the configured `max_tokens` field and `reasoning_effort: "low"`, dispatched `read`, and echoed the corresponding result. Both raw captures replayed on live Copilot with HTTP 200, ending in `tool_calls` and `stop`, respectively.

The real Pi behavior run `pi-neon-multiple-tools-20261208-094459-893` then used a bridge subprocess and live Copilot to complete four successful `read`, `write`, `edit`, and `read` calls. The resulting file contained `81` and `16031`, the client settled without aborting, and five upstream requests targeted Neon on Chat Completions. Matching result IDs and `reasoning_opaque` appeared in the follow-up histories.

## Goals and scope

Enable opt-in `gemini-4-neon` coding-agent use in all four clients. The first release covers text, streaming, cancellation, token usage, local function tools, and replay of tool results across turns. Native Gemini support means the unmodified CLI uses its Google Gemini Developer API format via gateway configuration.

Add connection commands for Gemini CLI and Antigravity CLI. Google documents `modelProvider: "gemini"` and process environment keys for Antigravity CLI's Gemini-compatible endpoint. The desktop Antigravity App sends API-key requests directly to Google's public endpoint. [Antigravity CLI configuration](https://antigravity.google/docs/install?tab=cli#using-a-gemini-api-key) [Antigravity model documentation](https://antigravity.google/docs/models/)

The baseline covers one exact model ID and localhost client configuration. Investigate images, search and other provider-hosted tools, structured output, and file, embedding, and Vertex/Cloud Code Assist APIs only to the extent needed to understand the captured client path. Document the operations established by this change. Any feature required for one of the four baseline tasks belongs in that leg's implementation and acceptance evidence.

## Decisions

### Share the Chat Completions backend for Codex, Claude Code, and Pi

Register an exact-ID Neon Chat Completions profile and let `ModelRoutePlanner` select it after location rewrites without applying an Anthropic or Responses profile. Keep other Chat Completions families outside this registration. Extend `CopilotClient` with fixed Chat Completions and Interactions destinations using the existing immutable auth lease, pre-header retry rules, and upstream timeouts. Register the strategy with the existing scoped pipeline and update the framework contract before implementation.

The shared strategy maps the IR to Chat Completions and turns buffered responses and SSE into Anthropic-shaped IR for the existing response inspection and outbound adapters. Reuse existing event and stream abstractions. Track calls independently by index, accumulate arguments until valid, and preserve IDs across result replay. Use final cumulative usage once, with the cached/prompt/output counters mapped by their observed semantics. Distinguish truncation, refusal, incomplete transport, tool calls, and clean final text using captured finish and terminal frames. Reuse downstream protocol keepalive semantics on both legacy client edges.

Probe default and unsupported effort handling using real client request captures before creating any replacement policy. Prefer a native accepted value when the client and backend expose the same value. Document any measured client vocabulary conversion and its resulting wire value. Capture and replay inbound tool-heavy requests for every request rewrite that solves a backend rejection and add the corresponding live contract checks.

### Translate client semantics before committing to compatibility claims

For Claude Code, use the existing `/cc/v1/messages` entry point. Exercise client tool schemas, tool grouping, stop sequences, output limits, and a follow-up containing echoed history. Probe Claude's real token-count payload separately and map errors into the Anthropic wire envelope. Preserve relevant request ordering and existing response inspection, including tool input validation.

For Codex, use the existing Responses adapters and exact-ID overrides. Capture headless, app-server, and desktop-equivalent requests before finalizing its tool mapping. Where a capture contains named namespaces or grammar tools, preserve identity with deterministic collision-checked upstream function names and a string-valued JSON argument for grammar input, then reconstruct the original Responses call type, namespace, and raw input before dispatch. Decide how each encountered Responses-only input crosses the target API by testing its observable effect, including `additional_tools`, developer messages, and local tool outputs. Return an actionable client-format error for required semantics without an equivalent. Compare usage and termination against a real Codex turn, including the second request carrying echoed calls. Require official Codex metadata and real `model/list` selection before claiming picker support. Exact-ID inference can be verified independently.

Treat opaque reasoning as provider- and resolved-model-specific. Compare native omission against same-model replay on real captured multi-tool turns. Where replay is needed and the client echoes a valid carrier, use its own opaque fields with validated bridge provenance. Keep raw upstream reasoning text and internal metadata out of visible assistant output. Test a subsequent reroute to another model for foreign-state isolation.

### Serve native Gemini Developer API at the edge

Capture the pinned real Gemini CLI's local gateway requests first, including model selection, any list/get operations, `generateContent`, `streamGenerateContent?alt=sse`, and `countTokens`. Use `/gemini` as the SDK base and support the captured API version, with `v1beta` as the initial Developer API target. Verify exact `--model gemini-4-neon` selection and use a documented model mapping only if the unmodified CLI requires it.

Use Copilot `/interactions`. Live tests with a captured `read_file` declaration from each real Google terminal client returned a thought signature and two calls. Echoing both calls with matching result IDs and the thought step returned both values in order. Removing only the thought step reproduced HTTP 400 `invalid_request` for the missing signature in both cases. The native adapter carries signatures through the same Gemini part as the subsequent model output and reconstructs the preceding Interactions thought step on replay. Translate Google camelCase request/response fields and OpenAPI-style function declarations at this boundary. Map ordered user/model contents, system instructions, generation config, function declarations, calls, and responses into the proven upstream representation. Emit Google candidates, finish reasons, usage metadata, and correctly framed SSE. Translate upstream failures into Google's status/error envelope. Keep all request state scoped to the request or carried legitimately in client history.

The Gemini CLI defaults include `topK: 64`. Copilot rejected `generation_config.top_k` while the rest of its captured generation settings were accepted. Validate the full captured tool-rich request before treating this default as an omitted sampling field. Serve discovery from eligible live model metadata and the operations the bridge actually implements. Use a live-tested count path if it accounts for the translated payload. If counting requires estimation, specify and verify the basis and disclose the approximation to operators.

### Keep the Pi route a narrow transport

Expose `POST /pi/v1/chat/completions` for the exact ID and document an isolated Pi `models.json` provider with the `openai-completions` API and loopback base URL. Use Pi's existing compatibility settings for live-proven differences, including output limit field, effort choices, and stream usage behavior. Validate the JSON envelope and model before sending. Forward accepted requests, JSON responses, SSE, and upstream application errors faithfully. Verify reasoning replay behavior on the supported Pi version and honor aborts by disposing the upstream stream. Add model listing only if the captured Pi configuration calls for it.

### Use the existing connection configuration workflow

Implement the new commands in the web-host-free `Hosting/ClientConfig` composition root. Derive the loopback `/gemini` base from the same port options as the other clients. Reuse the plan, status, and backup/write behavior. Protect unrelated settings, preserve model and behavioral choices, and keep credential values out of the normal preview and status output.

Confirm Gemini CLI's effective gateway environment-file and auth setting precedence in an isolated `GEMINI_CLI_HOME`. For Antigravity CLI, confirm the settings location and whether process-scoped environment can be supplied by a generated launcher. Its settings must select `modelProvider: "gemini"`, and the supported binary reads `GOOGLE_GEMINI_BASE_URL` and `GEMINI_API_KEY` from its process environment. Use a client-scoped launcher or equivalent verified invocation, since a saved `.env` alone has no effect. Keep the endpoint and local placeholder confined to the configured client invocation. Verify both commands by running the native clients with the generated files and tracing the exact model request to the bridge.

## Risks and trade-offs

| Risk | Validation or mitigation |
| --- | --- |
| A tool call looks valid on the wire but fails in the client dispatcher | Require actual local tool effects, matching call/result IDs, and a second model turn in each client's own evidence. Codex also requires the selected SQLite dispatch log. |
| A tool call loses its namespace, grammar, position, or native signature | Replay real client captures with two concurrent calls, order-sensitive history, and an echoed result. Mutate a key mapping to prove the corresponding regression assertion fails. |
| Copilot advertises a capability its live integrator rejects | Probe exact model and endpoint. Test the supported path with an account permitted to use Neon and verify captured requests for every rewrite. |
| A permissive SSE parser reports success after truncation or an upstream error | Validate finish and terminal semantics for each upstream mode, and exercise malformed frames, idle timeout, and cancellation after headers. |
| New routes alter existing model selection, timeouts, or auth | Reuse existing request limits and transport policies. Run the existing solution tests and shared-path real Codex and Claude baselines. Verify that downstream keys are absent from upstream headers, diagnostics, and trace files. |
| Package sources and installed clients can differ from the reviewed release | Pin and record the tested versions. The Gemini CLI release publishes a runnable bundle and Pi publishes Windows ZIPs and SHA-256 sums. Use isolated client homes for the behavior runs. [Gemini CLI release](https://github.com/google-gemini/gemini-cli/releases/tag/v0.72.1) [Pi release](https://github.com/earendil-works/pi/releases/tag/v1.8.0) |

## Rollout

Build and verify each leg as a separate work package on the same OpenSpec change. Keep all entry points opt-in through exact model selection or explicit client configuration. Publish the four client verdicts, concrete setup, version constraints, and measured feature boundaries together before marking the change complete. Operators can revert to their normal client configuration independently of the other paths.
