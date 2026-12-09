## 1. Establish the wire contracts

- [x] 1.1 Pin the test client versions and collect sanitized request captures from the actual Codex headless and app-server paths, Claude Code, Gemini CLI gateway, and Pi custom provider. Record client requests for model selection, startup, token counting, first generation, and echoed tool results. Capture desktop-only Codex shapes at the HTTP edge when the headless path cannot produce them.
- [x] 1.2 Add reproducible Neon Chat Completions probes and a reviewed contract snapshot. Cover full effort vocabulary, default effort, usage/finish frames, ordered and parallel calls, tool schemas and names, role ordering, token limits, and replay with and without `reasoning_opaque`. Recheck each prospective rewrite with a streaming, tool-rich capture and guard the observed upstream facts with a live contract comparison.
- [x] 1.3 Probe Interactions with the Gemini CLI's tool schemas, streamed signatures, a stateless signed multi-call replay, and model selection. Compare the Claude and Gemini count payloads against paired generation usage. Record the Gemini upstream backend decision in the design before implementing that adapter.
- [x] 1.4 Update `docs/pipeline-design.md` with the verified route topology and DTO/SSE ownership. Record the documented loss and error behavior for required semantics that differ between each captured client and its backend.

## 2. Shared transport and Chat Completions

- [x] 2.1 Add fixed Copilot transport methods, using the existing authorization lease, retry, and timeout paths. Verify replay ownership, upstream selectors, and cancellation without credential or downstream header leaks.
- [x] 2.2 Add the exact Neon profile, route planner branch, and scoped Chat Completions strategy registration. Test explicit selection, a location rewrite, unsupported IDs, and preservation of existing native routes.
- [x] 2.3 Translate supported IR messages, ordered system instructions, tools, calls/results, and generation controls into Chat Completions, with source-generated DTOs and documented dispositions for unsupported fields. Cover grouped and parallel calls and reject mismatched tool results in client form.
- [x] 2.4 Implement buffered Chat Completions to IR, including correct tool inputs, finish reasons, usage, and upstream error handling. Exercise content/type errors and inspect the wire output through both existing adapters.
- [x] 2.5 Translate Chat SSE incrementally through the common stream abstractions. Test fragmented/indexed tool calls, arguments, interleaved text, cumulative and terminal usage, `[DONE]`, truncated streams, idle/keepalive, cancellation, and overlapping requests.

## 3. Pi and Claude Code

- [x] 3.1 Implement and document the Neon-only Pi Chat Completions route. Derive the custom provider's capability flags from its captured request and the upstream probes. Verify exact request/response/SSE/error fidelity and abort behavior.
- [x] 3.2 Run the isolated real Pi through a multi-tool task. Record the client-owned tool calls, outputs, final result, same-model reasoning replay where emitted, and matching upstream requests.
- [x] 3.3 Complete the Claude Code wire mapping for generation and count tokens, including native error/result envelopes and same-model opaque replay where needed. Exercise request ID correlation, tool schemas, and live or estimated count behavior.
- [x] 3.4 Run real headless Claude Code with Neon on a dependent multi-tool task. Check its stream-json transcript and scratch side effect, then match the result replay and model on the upstream trace.

## 4. Codex

- [x] 4.1 Map the captured Responses input contract into the Chat strategy. Handle advertised and additional local tools, namespace and grammar identity, developer message order, and unsupported Responses-only features explicitly.
- [x] 4.2 Reconstruct tested function and grammar output items, identifiers, lifecycle, usage, and terminal errors through the existing Codex outbound adapter. Verify namespace/grammar round-trip with old and current captures, including the next request and rerouted reasoning history.
- [x] 4.3 Check the pinned official catalog for complete Neon metadata. If eligible, project it using the existing Codex catalog rules and verify real, visible `model/list` selection. Otherwise document exact-ID selection and test that no picker row is synthesized.
- [x] 4.4 Run real Codex headless and applicable app-server scenarios through Neon with multiple dependent tools, including the sampled namespaced and grammar dispatch. Read the relevant SQLite dispatch window and verify scratch outputs and matching call/result traces.

## 5. Native Gemini CLI

- [x] 5.1 Add the captured Gemini Developer API operations under `/gemini`, with strict model resolution, the native Google JSON/error shape, and metadata limited to implemented operations.
- [x] 5.2 Translate GenerateContent requests through the verified Copilot backend and translate buffered replies into Gemini candidates, including local functions, role/part order, opaque signatures, finish reasons, and usage. Provide the verified count operation and document its precision.
- [x] 5.3 Implement native Gemini SSE relay and test client echo of signed call parts and function responses. Cover cancellation, malformed events, upstream failure, and concurrent calls.
- [x] 5.4 Run the unmodified pinned Gemini CLI in gateway mode against the isolated bridge. Confirm exact-ID model selection, native request formats, multiple dependent local tool effects, returned results, and final completion in client-owned evidence.

## 6. Cross-client acceptance

- [x] 6.1 Run the contract scenarios, mutation checks, full non-integration suite, and native Codex-to-GPT real-client baseline. Record the live Claude-to-Claude verification outcome.
  - **Native Claude model support: UNVERIFIED.** The project's Copilot test account no longer has Claude access. The owner approved closing this change with the live Claude-to-Claude baseline unverified. Claude Code to Neon and the native Claude Code fixture passed. See [verification](../../../../docs/gemini-neon-verification.md).
- [x] 6.2 Verify the JIT build and a local Native AOT publish, including the new endpoint and JSON contexts. Run a smoke against the published binary and retain the cross-platform Native AOT jobs in CI.
- [x] 6.3 Document exact commands or configuration for each client, tested versions, live capability and error limits, and the independent Codex picker outcome. Link the four client-owned verdicts and review all OpenSpec requirements before completing the change.

## 7. Gemini and Antigravity configuration

- [x] 7.1 Capture the effective gateway/auth configuration for Gemini CLI and Antigravity CLI in isolated homes. Determine the Antigravity CLI launch configuration and any native request shapes required alongside Gemini CLI.
- [x] 7.2 Add `config gemini-cli` and `config antigravity` with port override, dry run, safe writes, and status reporting. Test backup, repeat execution, malformed configuration, preserved user settings, and secret-free status through the existing config command entry points.
- [x] 7.3 Verify both generated configurations with real headless clients on the isolated bridge. Confirm exact-ID inference and native tool execution on Antigravity CLI, reuse the Gemini CLI execution verdict, and document the launch commands and effective settings.

## PR follow-up

- [x] Canonicalize generated launcher line endings so a CRLF checkout preserves idempotent configuration. The targeted tests failed with normalization disabled and passed after restoring it on the same CRLF source.
- [x] Close native Gemini responses at the terminal event, preserve translated Chat keepalives while buffering tool arguments, and normalize malformed Chat frames to bounded stream failures.
- [x] Reject unsupported Gemini and Chat constraints before inference. Forward the parallel-tool flag and reject an upstream violation before emitting tools. Live Chat probes demonstrated why accepting the fields alone is insufficient.
- [x] Discard summary-only and ID-only Responses reasoning when a conversation moves to Neon. An actual Codex app-server turn replayed both items, completed its tools, and confirmed the items were absent from the upstream request.
- [x] Reject cached content and other unsupported explicit native Gemini request options before inference or token counting. Tests cover direct generation and count requests plus wrapped count requests.
- [x] Verify and address the fifth review's fidelity concerns. Reject unsupported Chat conversation state and reasoning controls, expose requested Gemini thought summaries, and preserve tool-schema values while retaining the native Claude wire projection.
- [x] Verify and address the sixth review's sampling and termination concerns. Preserve supported Chat sampling controls, reject unrepresentable custom stops, report filtered or truncated output accurately, and return a native Gemini incomplete finish when Interactions omits its cause.
- [x] Verify and address the seventh review's strict-tool concerns. Preserve explicit non-strict Chat definitions, reject unverified strict enforcement and unsupported Gemini declaration options, and rerun the live client matrix.
- [x] Pin the generated Gemini launchers to the bridge's supported API version and reject ambiguous historical tool aliases before inference. Verify both launchers with inherited `v1` and rerun the real Codex namespaced function and custom tool replay.
