## MODIFIED Requirements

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
