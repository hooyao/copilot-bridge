## Why

GitHub Copilot serves Google's `gemini-4-neon`, but the bridge has no working route that lets Codex, Claude Code, Gemini CLI, or Pi run an agent task on it. All four clients need a supported path for streaming generation and multi-turn tool execution through the existing Copilot login.

## What Changes

- Enable exact-ID Neon selection through `/codex/responses` and `/cc/v1/messages`, with separate real-client evidence for each protocol.
- Add a native Gemini Developer API surface under `/gemini` for Gemini CLI gateway mode. Support the generation, token counting, and model discovery operations required by the tested CLI version.
- Add `config gemini-cli` and `config antigravity` for the two terminal clients, including dry runs and connection status. Verify that each unmodified CLI reaches the bridge with the generated configuration.
- Add a Chat Completions surface under `/pi/v1` and document a Pi custom provider for Neon.
- Record the measured upstream capabilities and document the client versions, configuration, and supported operations. Treat the Codex picker as an independent acceptance condition tied to complete official metadata.

## Capabilities

### New Capabilities

- `gemini-neon-client-support` — Defines Neon routing, protocol contracts, and real execution acceptance for Codex, Claude Code, Gemini CLI, and Pi.

### Modified Capabilities

- `client-autoconfiguration` — Adds safe connection setup and drift reporting for Gemini CLI and Antigravity CLI.

## Impact

- Affects host endpoints, authenticated Copilot transport, model routing, the shared Anthropic-shaped pipeline, source-generated JSON, and the headless test harness.
- Adds Gemini CLI gateway and Pi configuration examples using existing bridge authentication. Existing client defaults, native routes, and catalog contracts continue to apply.
