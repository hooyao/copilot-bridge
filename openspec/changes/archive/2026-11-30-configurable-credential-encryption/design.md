## Context

`CredentialService` owns credential lifecycle through `CredentialStore`; `TokenStore` selects the platform protector. Server DI and standalone `AuthService` construction currently compose this separately. The source-generated credential record already contains the complete JSON payload, and atomic writing enforces Unix mode 0600.

## Goals / Non-Goals

**Goals:** A default-on `Authentication.EncryptCredentials` option applied consistently to all readers and writers, plaintext JSON when disabled, and an actionable mode-mismatch error without file mutation.

**Non-Goals:** Automatic encrypted/plaintext conversion, live configuration reload, OAuth protocol changes, or client compatibility changes.

## Decisions

- Use the existing authentication configuration section, with a POCO default of `true` so omitted keys preserve encryption.
- A nullable `ITokenProtector` in the internal store represents explicit plaintext mode. The store serializes the same record and skips Protect/Unprotect when no protector is supplied. This avoids an extra identity protector and preserves the atomic commit/readback path.
- Resolve the selection at server and standalone composition roots. Default standalone construction loads the same executable-local appsettings as serving; login reuses that configuration for its success message.
- Do not sniff formats or retry with another protector. Read/decrypt/JSON failures mention the selected setting, that the file was preserved, and `auth login`. Diagnostics exclude payloads and exception bodies.
- Retain existing legacy encrypted migration when encryption is enabled. Plaintext mode does not migrate old encrypted files; when they are the only input, report re-login without touching them. A successful explicit login may replace the authority and clean old artifacts as usual.

## Risks / Trade-offs

- [Plaintext exposes access and refresh tokens to anyone who can read the file] → Make this explicit in the option comment and documentation; retain owner-only Unix permissions and secret redaction.
- [Changing the option makes the previous file unreadable] → Preserve it until explicit login succeeds, and give an actionable error. Restoring the old setting restores readability while the original file remains intact.
- [Server and CLI choose different storage modes] → Cover configuration defaults and both composition paths with offline CLI verification and focused persistence tests.

## Migration Plan

Deploy with the option enabled by default. Operators opting out restart and run `auth login` if an encrypted credential exists. No automatic conversion occurs; rolling back the option requires another explicit login once the file was replaced.
