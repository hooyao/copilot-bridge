## Context

Pi 1.8.0 lets a custom provider set the API and base URL per model. The bridge
already serves native Gemini, Responses, and Anthropic Messages in separate
namespaces.

## Goals / Non-Goals

- Generate a single Copilot Bridge picker catalog for the signed-in account.
- Preserve unrelated Pi providers and settings.
- Use supported inference APIs without adding a Pi namespace on the server.
- Keep model eligibility tied to the same route support used for inference.
- Group endpoints by wire format. Use `/claude`, `/openai`, and `/gemini`,
  and register `/cc` and `/codex` on the same handlers for compatibility.
  Microsoft MAI and OpenAI models served through Responses
  share the same endpoint.

## Decisions

- Combine live Copilot discovery with bridge route support. Use the same
  native Gemini eligibility as the Gemini gateway, use Responses for exact
  routed and profiled Responses models, and use Messages for Claude models
  accepted by the existing Messages route planner. When a Claude model has
  no exact profile, take its picker capabilities from live discovery.
- Store a loopback URL per model and a local placeholder key. A fresh
  `config pi` refreshes the catalog. It uses the bridge authentication facade
  without starting the server.
- Replace the recognized legacy Neon provider and use the shared config
  writer. A failed model lookup leaves the file intact.
- Register `config claude-code` as an alias of `config cc`. Both use the
  existing `claude-code` configurator ID and write the canonical `/claude`
  URL. The Codex configurator,
  including native image mode, writes `/openai`. Gemini terminal configuration
  continues using `/gemini`.

## Risks / Trade-offs

Copilot discovery can diverge from runtime access. Retain upstream inference
errors, test actual model selection and tool replay, and refresh the provider
after account changes.
