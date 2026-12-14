## MODIFIED Requirements

### Requirement: Config command family

The CLI SHALL expose `config cc`, `config codex`, and `config status`.
The legacy `config claude-code` command SHALL be an alias of `config cc`. `config cc` SHALL accept `--scope global|repo`. `config codex` SHALL
intentionally target only the user/global `~/.codex/config.toml` baseline and
SHALL NOT accept `--scope`; this is a bridge-command limitation, not a claim that
Codex lacks project/profile/CLI configuration layers. All write subcommands SHALL
accept `--port <n>` and `--dry-run`.

The help/error text for `config codex` SHALL state that higher-precedence Codex
project/profile/CLI overrides are outside the command's scope and can supersede
the global provider for a particular client process.

#### Scenario: Claude Code global scope writes user settings

- **WHEN** the user runs `config cc --scope global`
- **THEN** the bridge updates only its connection-owned keys in global settings.

#### Scenario: Claude Code repo scope targets the local settings file

- **WHEN** the user runs `config cc --scope repo`
- **THEN** the bridge targets `./.claude/settings.local.json`, never the shared repo settings file.

#### Scenario: Codex command is global-only

- **WHEN** the user views help or attempts a scoped Codex configuration
- **THEN** the CLI says this command writes only global `~/.codex/config.toml`
- **AND** warns that project/profile/CLI overrides can supersede it.

#### Scenario: Codex rejects a scope flag

- **WHEN** the user runs `config codex --scope repo`
- **THEN** parsing fails non-zero before any file is written
- **AND** the command help identifies the global-only baseline and the higher-precedence override boundary.

#### Scenario: Unsupported scope is rejected before any write

- **WHEN** a subcommand receives a scope outside its declared support
- **THEN** it fails non-zero and writes no file.

#### Scenario: Dry-run support remains available

- **WHEN** either connection command is invoked with `--dry-run`
- **THEN** it prints the exact planned connection/auth edits and performs no write.

### Requirement: Connection facts derived from appsettings

The bridge SHALL derive the connection URL from `appsettings.json` `Server:Port`
(default 8765), overridable by `--port`. The written Claude Code base URL SHALL
be `http://localhost:{port}/claude` and the Codex `base_url` SHALL be
`http://localhost:{port}/openai`. The derivation SHALL use the same strongly-typed
options binding the server uses, not ad-hoc key reads.

#### Scenario: Port comes from appsettings by default

- **WHEN** `Server:Port` is 8765 and no `--port` is given
- **THEN** the Claude Code base URL written is `http://localhost:8765/claude` and the
  Codex base URL is `http://localhost:8765/openai`

#### Scenario: CLI port overrides appsettings

- **WHEN** `Server:Port` is 8765 and the user passes `--port 18765`
- **THEN** the written base URL uses port 18765

#### Scenario: Non-default appsettings port is honored

- **WHEN** `Server:Port` is 9000 and no `--port` is given
- **THEN** the written base URL uses port 9000

### Requirement: Config status reports connection and authentication drift

The `config status` subcommand SHALL report whether each supported client points
at the appsettings-derived bridge endpoint and whether bridge-owned connection or
auth fields have drifted. Drift SHALL include port/base-URL drift and a Codex
bridge provider missing or differing in managed identity/command-auth fields.

User-owned timeout, retry, watchdog, first-party/1M, telemetry, and fallback
values SHALL be displayed as observations where useful but SHALL NOT be compared
to a bridge-derived expected value and SHALL NOT make connection status drifted.
`config status` SHALL modify no file.

#### Scenario: Reports matching connection configuration

- **WHEN** a client points at the appsettings-derived endpoint and its bridge-owned auth fields match
- **THEN** `config status` reports it as configured even when its user timeout values differ from bridge inactivity budgets.

#### Scenario: A non-bridge endpoint is reported as not pointed at bridge

- **WHEN** a Claude Code base URL has neither `/claude` nor `/cc` as its bridge path
- **THEN** status reports `not pointed at bridge`, not timeout drift.

#### Scenario: Reports drift when appsettings port changed

- **WHEN** the stored bridge base URL port differs from `Server:Port`
- **THEN** status reports drift and shows both URLs.

#### Scenario: Reports Codex discovery-auth drift

- **WHEN** the Codex provider base URL matches but its bridge-owned auth command, arguments, timeout, or refresh policy is absent or stale
- **THEN** status identifies that auth drift without printing credentials.

#### Scenario: User timeout difference is not drift

- **WHEN** Claude or Codex contains any explicit timeout/retry value
- **THEN** status preserves and reports that value without naming an expected bridge-derived replacement
- **AND** the value alone does not change connection status to `DRIFTED`.

#### Scenario: Status never writes

- **WHEN** `config status` runs
- **THEN** no client file is created or modified.

#### Scenario: Status tolerates malformed or unreadable files

- **WHEN** one client file is malformed, oddly typed, locked, or permission-denied
- **THEN** status reports that client as unreadable/not-configured and continues with the other client.

### Requirement: Isolation from the proxy server startup path

The `config` command SHALL run in a composition root that boots no web host, starts no Kestrel listener, and runs no hosted service. Its dependency graph SHALL exclude server and request-pipeline services. The Pi write command MAY use a short-lived authentication and Copilot client pair for model discovery. Other commands and status SHALL remain isolated from authentication and discovery.

#### Scenario: Config runs without binding a port

- **WHEN** any `config` subcommand runs while the bridge's default port is already in use by a running server
- **THEN** the command completes without a port-binding failure because it starts no listener

#### Scenario: Config graph excludes runtime services

- **WHEN** the config composition root is built
- **THEN** it does not resolve or construct the request pipeline, auth service, Copilot client, or any hosted service

## ADDED Requirements

### Requirement: Pi provider and model selection

The CLI SHALL expose `config pi` with `--port` and `--dry-run`. It SHALL write the `copilot-bridge` provider in Pi's `models.json`, located via `PI_CODING_AGENT_DIR` or the default user agent directory. The provider SHALL contain all account-discovered text models with a supported bridge protocol and sufficient published model metadata. Each row SHALL have its exact ID, display name, API, loopback base URL, input modalities, token limits, and supported reasoning choices when known.

#### Scenario: The account exposes models on several protocols

- **WHEN** discovery returns models for supported Gemini, Responses, and Anthropic Messages routes
- **THEN** the models are selectable in one provider with the correct per-model API, URL, and capabilities
- **AND** unrelated providers remain intact

#### Scenario: Models from different vendors use OpenAI Responses

- **WHEN** OpenAI and Microsoft MAI models have the same supported Responses API
- **THEN** Pi uses the same bridge OpenAI Responses endpoint for those models

#### Scenario: An account has access to Claude models

- **WHEN** Copilot advertises a Claude model on Messages and the bridge can route its ID
- **THEN** the model is selectable in the same provider through `/claude`
- **AND** an account without Claude access gets no Claude entries

#### Scenario: Copilot discovery cannot complete

- **WHEN** the user runs `config pi` and authenticated discovery fails
- **THEN** the command exits unsuccessfully and preserves the previous file

#### Scenario: Pi uses a home-relative agent directory

- **WHEN** `PI_CODING_AGENT_DIR` uses Pi's home-directory shorthand
- **THEN** `config pi` and `config status` resolve the same `models.json` path that Pi uses

#### Scenario: An existing provider uses the retired path

- **WHEN** `config pi` finds the documented legacy Neon provider using the retired local Pi route
- **THEN** it replaces the legacy entry with the current provider through the normal backup and safe-write path

#### Scenario: The user previews or repeats configuration

- **WHEN** the user runs `config pi --dry-run` or repeats a successful command with unchanged inputs
- **THEN** the command reports the catalog without writing any file
