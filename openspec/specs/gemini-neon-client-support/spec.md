# gemini-neon-client-support Specification

## Purpose

Define the bridge's Gemini 4 Neon routes, protocol fidelity, and real-client
verification for Codex, Claude Code, Gemini CLI, Antigravity CLI, and Pi.
## Requirements
### Requirement: Exact model routing and authorization

The bridge SHALL make `gemini-4-neon` available by explicit selection on supported client routes. For Codex and Claude Code, routing SHALL resolve the target after configured location rules run. The upstream request SHALL name the resolved exact model and use the bridge's existing Copilot authentication. The Gemini entry point SHALL accept only its documented operations and supported model IDs.

#### Scenario: A location selects Neon

- **WHEN** a configured location resolves a Codex or Claude Code request to `gemini-4-neon`
- **THEN** the upstream request names `gemini-4-neon` and reaches the verified Copilot endpoint for that client
- **AND** the bridge applies only the wire rules appropriate to the resolved backend

#### Scenario: An unsupported model is selected on a new route

- **WHEN** a request on `/gemini` names a model outside the supported set
- **THEN** the bridge returns a client-format model error before any upstream inference request

#### Scenario: Copilot rejects the model for this account

- **WHEN** the authenticated upstream rejects access to Neon
- **THEN** the client receives an actionable error that preserves the access failure semantics
- **AND** the bridge issues no inference on a substitute model

### Requirement: Neon generation in Claude Code

The bridge SHALL accept exact-ID Neon requests through `/cc/v1/messages`, serve equivalent buffered and streaming text and local tool calls, and preserve matching IDs and input objects through `tool_result` replay. It SHALL support the count-tokens route required by the tested Claude Code path and document whether the result is upstream-reported or estimated.

#### Scenario: The client echoes multiple tool results

- **WHEN** the model requests two tools and Claude Code echoes their results
- **THEN** each result is associated with the correct upstream call and remains in the proper message order
- **AND** the next streamed turn exposes the model's final text and usage in the Anthropic protocol

#### Scenario: The client counts a tool-rich request

- **WHEN** Claude Code sends its captured `/v1/messages/count_tokens` request for Neon
- **THEN** it receives a valid Anthropic count response based on the corresponding request contents and tool definitions

### Requirement: Neon generation in Codex

The bridge SHALL accept exact-ID Neon requests through `/codex/responses` and emit Responses API lifecycle, output items, and terminal usage that the supported client can consume. Translated tools SHALL preserve the identity, input shape, and call/output association required by the dispatch contract of the sampled Codex configurations. If a required request feature cannot be represented, the bridge SHALL return a descriptive client-format error.

#### Scenario: Codex dispatches a namespaced function and a custom grammar tool

- **WHEN** the tested Codex configurations expose a namespaced function and a custom grammar tool and Neon selects them
- **THEN** Codex receives the original namespace and function name for the function and a custom-tool call with raw input for the grammar tool
- **AND** the matching result for each is usable on the next model turn

#### Scenario: A historical call shares its Chat name with a different tool

- **WHEN** a historical function or custom tool call maps to the same upstream name as a different advertised or historical tool
- **THEN** the bridge returns a descriptive Responses-format 400 before inference

#### Scenario: Codex picker support is reported

- **WHEN** Neon is published as an available Codex picker entry
- **THEN** the entry has complete official, provenance-recorded source metadata and real `model/list` returns it once, visibly, with verified effort choices
- **AND** a task started by selecting that row executes tools using the exact upstream model

#### Scenario: A pinned catalog lacks the exact official model resource

- **WHEN** the applicable official Codex metadata cannot provide a complete Neon entry
- **THEN** the bridge serves no synthesized Neon picker entry
- **AND** exact-ID inference can still be selected and verified independently

### Requirement: Native Gemini CLI gateway

The bridge SHALL serve the supported Gemini CLI's native Gemini Developer API through `/gemini`, including buffered and streaming content generation, token counting, and the model discovery operations required by the captured version. Requests and responses SHALL use the Gemini protocol's role and part structure, candidates, finish reasons, usage, and error envelopes. Model metadata SHALL identify supported operations and use measured or explicitly sourced capacities.

#### Scenario: The unmodified Gemini CLI uses its Google gateway

- **WHEN** the CLI is configured with the bridge gateway and selects `gemini-4-neon`
- **THEN** the selection and requests use the Gemini Developer API and each inference request reaching Copilot names the exact ID
- **AND** streaming results arrive as Gemini SSE candidates consumed by the CLI

#### Scenario: The generated launcher inherits another Gemini API version

- **WHEN** the process launching Gemini CLI or Antigravity CLI has a conflicting Google API version
- **THEN** the generated launcher selects the bridge's supported `v1beta` version for the client session

#### Scenario: The CLI sends a native function response

- **WHEN** the client echoes a model function-call part and a function-response part, including a provider-issued thought signature when present
- **THEN** their identifiers, signature association, and ordering survive translation and the result reaches the correct call
- **AND** the client can consume the next model turn

#### Scenario: The upstream reports a content filter or stream failure

- **WHEN** an inference is filtered, truncated, or fails before its confirmed terminal event
- **THEN** Gemini CLI receives its corresponding finish or error semantics
- **AND** the bridge emits no normal completion for the failed stream

### Requirement: Pi custom provider

The bridge SHALL configure Pi's `google-generative-ai` API for Neon with the shared native Gemini gateway at `/gemini/v1beta`. The gateway SHALL use existing Copilot authentication and preserve supported text, local tool call and result associations, and signatures through native Gemini replay.

#### Scenario: Pi replays Copilot tool history

- **WHEN** Pi selects Neon and executes local tools from native Gemini SSE
- **THEN** Pi posts the results to the Gemini gateway with matching call IDs and signatures
- **AND** Copilot receives the corresponding function calls and results and Pi consumes the final response

#### Scenario: Copilot returns an application error

- **WHEN** Copilot returns a non-2xx response for a valid Pi request to the Gemini gateway
- **THEN** Pi receives the upstream status and a Gemini error envelope with the provider's error message, subject to the existing Copilot authentication recovery behavior

#### Scenario: The retired Pi inference route is requested

- **WHEN** a request targets `POST /pi/v1/chat/completions`
- **THEN** the bridge does not route the request to inference

### Requirement: Translation fidelity and request isolation

Translated routes SHALL preserve supported text, call/result correlation, output limits, and final usage. Any bridge-specific opaque reasoning replay carrier SHALL be scoped to the protocol and resolved model that produced it. Unsupported semantics SHALL use a documented downgrade with evidence or an actionable client-format error. Stream cancellation SHALL release its upstream response and SHALL preserve the independence of other requests. Normal logs and forwarded authentication SHALL exclude downstream keys, Copilot credentials, and raw provider reasoning content.

#### Scenario: A conversation changes models

- **WHEN** a request contains replayable opaque state produced by another model or protocol
- **THEN** that state is absent from the upstream request for Neon
- **AND** otherwise supported history remains usable

#### Scenario: Cumulative usage arrives across multiple chunks

- **WHEN** Copilot supplies repeated or cumulative token counts before its terminal event
- **THEN** the translated protocol reports the final counts once according to its usage semantics

#### Scenario: A client disconnects during concurrent streams

- **WHEN** one stream is cancelled while another is active
- **THEN** its upstream read is cancelled or disposed, and the other stream continues with its own state and usage

#### Scenario: A request includes an unsupported output or function-calling constraint

- **WHEN** the Claude Code or Codex translation requires structured output, or a native Gemini generation or count request specifies an unsupported cached resource, generation constraint, or function restriction
- **THEN** the bridge returns a client-format 400 before contacting the model

#### Scenario: The client disables parallel tool use

- **WHEN** a translated Chat request disables parallel tools
- **THEN** the bridge sends `parallel_tool_calls: false` and fails the turn if Copilot still provides multiple calls
- **AND** none of those calls is dispatched through the client

#### Scenario: Upstream leaves the connection open after Gemini completion

- **WHEN** a terminal Gemini event has been flushed
- **THEN** the bridge completes the client response and releases the upstream stream

#### Scenario: Upstream Chat tool fragments are buffered

- **WHEN** upstream tool fragments continue arriving without producing client output
- **THEN** the bridge emits downstream keepalives at the configured interval

#### Scenario: A native Gemini client requests thought summaries

- **WHEN** the client enables `includeThoughts` and Copilot supplies summary text
- **THEN** the bridge returns that text in Gemini thought parts
- **AND** the opaque signature stays on the following replayable output part

#### Scenario: A native Gemini or Claude tool schema includes data and constraints

- **WHEN** the schema includes examples, defaults, or additional JSON Schema keywords
- **THEN** the bridge retains those values while translating Gemini's schema type enums

#### Scenario: A translated Chat request relies on unsupported state or reasoning controls

- **WHEN** a request specifies server-managed conversation state, unsupported context edits, or a non-default reasoning control that Chat cannot represent
- **THEN** the bridge responds with a client-format 400 before inference

#### Scenario: A translated Chat request specifies supported sampling controls

- **WHEN** Claude Code or Codex supplies `temperature` or `top_p`
- **THEN** the bridge forwards the numeric controls to Chat Completions

#### Scenario: A translated Chat request supplies custom stop sequences

- **WHEN** a request supplies a custom stop sequence and Chat Completions does not identify the matched sequence
- **THEN** the bridge rejects the request before inference

#### Scenario: Chat Completions filters or truncates the output

- **WHEN** Chat Completions reports a content filter or token-limit finish
- **THEN** Claude Code receives the corresponding refusal or max-tokens reason, and Codex receives an incomplete response with the corresponding reason
- **AND** partial tool calls from that turn are not emitted

#### Scenario: Gemini Interactions ends an incomplete turn without a cause

- **WHEN** Interactions marks the turn incomplete and omits the reason
- **THEN** the native Gemini response uses the `OTHER` finish reason
- **AND** unfinished tool steps and the provider continuation token are not emitted

#### Scenario: A translated tool requests strict provider-side validation

- **WHEN** Claude Code or Codex sets `strict: true` on a tool definition
- **THEN** the translated Chat route rejects the request before inference because strict schema enforcement is unverified
- **AND** a supported definition with `strict: false` retains that setting on the Chat wire

#### Scenario: A Gemini function declaration specifies unsupported behavior or multiple schemas

- **WHEN** a native Gemini function declaration specifies non-blocking behavior, an output schema, or both input schema formats
- **THEN** the bridge returns a client-format 400 before inference

### Requirement: Real client execution determines acceptance

The change SHALL require separate live, headless Gemini 4 Neon verdicts for Codex, Claude Code, Gemini CLI, Antigravity CLI, and Pi against a bridge subprocess on an isolated port. Each run SHALL record the pinned version, resolved upstream model, client-owned evidence, and its own outcome. At minimum the task SHALL trigger multiple local tools with dependent steps, produce a verified side effect, feed results back through the bridge, and complete afterward. Codex SHALL additionally have a manifest-selected, nonempty dispatch log without routing or payload errors. The affected native Codex-to-GPT baseline SHALL pass. For this rollout, the owner approved closure with the live Claude-to-Claude baseline unverified because the project's Copilot test account lost access to native Claude models. The project SHALL disclose that verification limitation.

#### Scenario: A real client completes the task

- **WHEN** the client transcript or event log shows tool dispatch and results, a scratch-workspace check verifies the side effect, and the upstream trace confirms matching replay on Neon
- **THEN** the tested client and configuration qualify for a PASS

#### Scenario: The bridge returns 200 but the client cannot dispatch

- **WHEN** an upstream request succeeds yet the real client fails dispatch, abandons a tool, or lacks the required evidence
- **THEN** that run is reported as FAIL or UNVERIFIED with its specific reason
- **AND** the change cannot be marked complete until all required Neon client runs pass

#### Scenario: The validation account cannot access native Claude models

- **WHEN** the project's Copilot test account cannot run a live Claude-to-Claude baseline
- **THEN** the verification record marks native Claude model support as UNVERIFIED and identifies the account limitation
