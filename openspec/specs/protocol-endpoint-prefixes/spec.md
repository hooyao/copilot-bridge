# protocol-endpoint-prefixes Specification

## Purpose

Define the canonical protocol routes and their compatibility aliases.

## Requirements

### Requirement: Protocol-first HTTP routes

The bridge SHALL group inference routes by API wire format. Anthropic Messages
SHALL use `/claude`, OpenAI Responses and Images SHALL use `/openai`, and the
Gemini Developer API SHALL use `/gemini`. The historical `/cc` and `/codex`
prefixes SHALL address the same operations through the same handlers, without
redirecting requests.

#### Scenario: A client uses either supported prefix

- **WHEN** a client sends a Messages, Responses, model discovery, Anthropic token count, or OpenAI Images request through the canonical path or its legacy alias
- **THEN** method, payload, streaming, error mapping, and authentication behavior are equivalent

#### Scenario: A model uses another vendor's API format

- **WHEN** a supported model from any vendor speaks OpenAI Responses
- **THEN** its compatible clients use the OpenAI Responses endpoint
