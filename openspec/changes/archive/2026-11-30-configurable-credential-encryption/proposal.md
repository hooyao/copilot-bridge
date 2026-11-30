## Why

Operators need to choose whether the executable-local credential file is encrypted. The current mandatory encryption prevents an explicit plaintext storage choice.

## What Changes

- Add `Authentication.EncryptCredentials`, defaulting to `true`, to the shipped configuration.
- When disabled, persist the complete versioned credential as source-generated plaintext JSON using the same atomic writes and restrictive Unix permissions.
- Read only the configured storage format. If an existing file cannot be read in that mode, preserve it and instruct the operator to run `auth login`; do not convert between modes.
- Apply the same selection to serving, standalone authentication commands, and authentication-backed diagnostics.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `auth-token-lifecycle`: Make at-rest encryption configurable while preserving credential semantics, atomic persistence, and secret-free diagnostics. Require actionable errors for storage-mode mismatches and skip legacy encrypted migration in plaintext mode.

## Impact

Authentication options, credential-store composition and persistence, CLI messages, unit tests, README, and token-storage documentation. No wire-protocol changes or new dependencies.
