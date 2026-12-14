## Why

Pi can select models across several native APIs through one custom provider.
A Pi-specific inference route duplicates the bridge's protocol surfaces and
restricts Pi to a single model.

## What Changes

- Add `config pi` to populate the Copilot Bridge provider in Pi's `models.json`.
- Use the signed-in account's discovery results and the bridge's supported routes
  to populate the picker. Give each model its own API, URL, and metadata.
- Route Neon through the native Gemini gateway and retire `/pi/v1`.
- Make `/claude` and `/openai` the primary protocol prefixes. Retain `/cc`
  and `/codex` as compatible aliases.
- Make `config cc` the primary Claude Code command, with `config claude-code`
  as an alias. Generate current protocol URLs in the connection commands.
- Verify the generated provider with real Pi selection and tool execution.

## Capabilities

### Modified Capabilities

- `gemini-neon-client-support` includes Pi on the native Gemini gateway.
- `client-autoconfiguration` adds the Pi provider and its model catalog.

### New Capabilities

- `protocol-endpoint-prefixes` defines canonical protocol routes and aliases.

## Impact

Existing Pi configurations on the retired route can migrate by running
`config pi`. Other providers remain editable in Pi.
