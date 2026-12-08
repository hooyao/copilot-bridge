## ADDED Requirements

### Requirement: Gemini terminal client connection commands

The CLI SHALL expose `config gemini-cli` and `config antigravity` and include their supported scopes in `config status`. Each command SHALL accept `--port` and `--dry-run`, derive the loopback `/gemini` endpoint from the bridge's normal port configuration, and set up its terminal client using the verified native gateway settings. If the client needs a process environment to consume the endpoint, the configuration command SHALL provide a client-scoped invocation with that environment.

#### Scenario: A configured Gemini CLI makes a native request

- **WHEN** the operator runs `config gemini-cli` and starts the supported client using the indicated invocation
- **THEN** the client uses the configured bridge port and native Gemini Developer API protocol
- **AND** the CLI can select the exact Neon ID and execute tools using the bridge

#### Scenario: A configured Antigravity CLI makes a native request

- **WHEN** the operator runs `config antigravity` and starts the supported `agy` using the indicated invocation
- **THEN** `agy` selects its Gemini provider and inherits the generated gateway connection values
- **AND** it can select the exact Neon ID and execute tools using the bridge

### Requirement: Safe writes and status for Gemini terminal clients

The new commands SHALL preserve unrelated client settings, preview their connection changes without writing when requested, and use backups and idempotent writes. They SHALL fail before modifying an existing configuration that they cannot merge safely. Configuration SHALL avoid storing a Copilot credential in client files, and normal dry-run and status output SHALL redact authentication values.

#### Scenario: Preview, apply, and reapply

- **WHEN** an operator previews and then twice applies identical connection parameters to an existing supported client configuration
- **THEN** preview causes no writes, the first apply saves the prior bytes and preserves unrelated settings, and the second apply leaves the output bytes identical

#### Scenario: Configured port changed

- **WHEN** the bridge port changes after the client is configured
- **THEN** `config status` reports the connection drift without printing credentials or updating any file
