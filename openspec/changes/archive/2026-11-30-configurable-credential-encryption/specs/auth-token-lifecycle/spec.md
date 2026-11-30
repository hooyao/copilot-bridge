## MODIFIED Requirements

### Requirement: One versioned executable-local credential file

The system SHALL use only `<exe-dir>/github_credentials.dat` as the runtime
credential authority. Authentication.EncryptCredentials SHALL default to true when omitted and SHALL select OS-specific encryption when true or plaintext JSON when false. The source-generated JSON SHALL contain a required
version that determines the complete credential semantics without consulting the
filename or token prefix. Unknown versions SHALL fail closed without mutation.

#### Scenario: Version 1 is loaded

- **WHEN** `version=1` is read
- **THEN** the service treats it as a legacy Copilot Plugin credential and preserves
  complete access/refresh/deadline/identity/generation state.

#### Scenario: Version 2 is loaded

- **WHEN** `version=2` is read
- **THEN** the service treats it as a GitHub CLI OAuth direct credential.

#### Scenario: Version 3 is loaded

- **WHEN** `version=3` is read
- **THEN** the service treats it as a Copilot Plugin exchanged credential
- **AND** requires the issuing OAuth App ID in `oauth_client_id`.

#### Scenario: Version 4 is loaded

- **WHEN** `version=4` is read
- **THEN** the service treats it as an explicit custom OAuth App direct credential
- **AND** requires a non-empty issuing client ID in `oauth_client_id`.

#### Scenario: Unknown version is loaded

- **WHEN** the file carries any unsupported version
- **THEN** authentication fails with an actionable unsupported-format error
- **AND** no credential file is rewritten or deleted.

### Requirement: Both legacy files migrate transactionally

When encryption is enabled and the new file is absent, the system SHALL migrate both historical formats under
one cross-process mutation lock. It SHALL prefer a valid
`github_credentials.v2.dat`, otherwise use a valid `github_token.dat`. It SHALL
atomically commit and re-open the new version-1 file before deleting both old files.

#### Scenario: Complete v2 record migrates

- **WHEN** the old v2 file decrypts and parses successfully
- **THEN** every access/refresh/deadline/type/scope/identity/generation field is
  preserved in version 1
- **AND** the raw mirror cannot override it.

#### Scenario: Raw token fallback migrates

- **WHEN** v2 is missing or unreadable and the raw token decrypts
- **THEN** a non-refreshable version-1 credential with unknown expiry is committed.

#### Scenario: Commit verification succeeds

- **WHEN** the new file is atomically written and normal readback matches the source
- **THEN** both `github_credentials.v2.dat` and `github_token.dat` are deleted
- **AND** only `github_credentials.dat` remains as credential data.

#### Scenario: Migration fails before verification

- **WHEN** protection, write, replace, readback, parsing, or comparison fails
- **THEN** both legacy credential files remain untouched and usable by the prior binary.

#### Scenario: Two processes migrate concurrently

- **WHEN** two bridge processes observe no new file
- **THEN** one migrates under the stable lock and the other reloads the committed file
  without deleting or overwriting a newer credential.

#### Scenario: Legacy cleanup is interrupted after verified commit

- **WHEN** the new file is verified but deletion of only one legacy file succeeds
- **THEN** the verified new file remains authoritative
- **AND** a later load retries deletion of every residual legacy credential under the
  same ordered locks.

### Requirement: Complete GitHub OAuth credential state is preserved securely
The system SHALL preserve the access token, issuing OAuth client ID, every expiry and rotating refresh-token field returned by GitHub device authorization, and an opaque credential-instance identity in a versioned credential record stored using the configured encryption mode. A fresh device login SHALL mint a new identity while refresh rotation SHALL preserve it. Credential serialization SHALL use the source-generated JSON context, and credential fields SHALL be written in plaintext only when Authentication.EncryptCredentials is false. Atomic replacement, verified readback, and Unix owner-only permissions SHALL apply in both modes.

#### Scenario: Device flow returns a refreshable credential
- **WHEN** GitHub completes device authorization with `access_token`, `expires_in`, `refresh_token`, and `refresh_token_expires_in`
- **THEN** the system persists all four values, their derived UTC deadlines, token type, and scope in the versioned record using the configured storage mode before reporting login success

#### Scenario: Device flow returns a non-expiring credential
- **WHEN** GitHub completes device authorization without expiry or refresh-token fields
- **THEN** the system persists the access token without inventing expiry metadata and continues to support it as a non-refreshable credential

#### Scenario: Fresh login reuses the initial generation number
- **WHEN** interactive device login replaces an older credential whose generation is also the initial value
- **THEN** the new record has a distinct credential-instance identity so running processes cannot confuse it with the rejected older credential

### Requirement: Authentication changes remain Native AOT and cross-platform compatible
The credential records, OAuth requests, and responses SHALL use source-generated JSON metadata and the existing runtime OS dispatch when encryption is enabled. The change SHALL add no reflection-based serialization, runtime-loaded assembly, or unguarded platform-specific API call.

#### Scenario: Native AOT build reads a versioned credential
- **WHEN** a published Native AOT binary loads, refreshes, and persists the credential on a supported OS
- **THEN** serialization succeeds through registered JSON metadata and the record follows Authentication.EncryptCredentials: DPAPI on Windows or the derived-key protector on Linux/macOS when true, plaintext JSON when false, with owner-only file permissions on Unix in both modes

### Requirement: Replacement login follows the configured OAuth provider

The stock configuration SHALL expose a conspicuous Authentication provider section
whose `UseCustomAppId` default is false and whose `CustomAppId` default is
`Ov23liSD97ZYGfIEHAZE`. Interactive login SHALL use the official Copilot Plugin App and
write exchanged version 3 while the switch is false. When the switch is true, login
SHALL use the configured custom OAuth App without `gh.exe` or a client secret and write
direct version 4 with its issuing client ID. Existing credentials SHALL retain their
recorded provider semantics until an explicit login replaces them.

#### Scenario: Stock configuration is safe and visible

- **WHEN** the shipped `appsettings.json` is inspected
- **THEN** its top-level Authentication section shows `UseCustomAppId` as false
- **AND** prepopulates `CustomAppId` with `Ov23liSD97ZYGfIEHAZE`
- **AND** explains that the setting selects the next login provider and requires restart/login to replace an existing credential.

#### Scenario: Default Device Flow uses the official provider

- **WHEN** `UseCustomAppId` is false and the bridge begins interactive login
- **THEN** it sends the official Copilot Plugin client ID and scope `read:user`
- **AND** sends no client secret
- **AND** successful authorization writes exchanged version 3.

#### Scenario: Custom Device Flow uses the configured provider

- **WHEN** `UseCustomAppId` is true and the bridge begins interactive login
- **THEN** it sends the configured `CustomAppId` and scope `read:user`
- **AND** it sends no client secret.

#### Scenario: Custom Device Flow is disabled

- **WHEN** GitHub rejects the device-code request with `device_flow_disabled`
- **THEN** login reports that bounded OAuth error code and the HTTP status
- **AND** it does not expose the OAuth response body or any credential material.

#### Scenario: Enabled custom provider is missing

- **WHEN** `UseCustomAppId` is true and `CustomAppId` is null, empty, or whitespace
- **THEN** configuration validation fails before Device Flow or serving begins
- **AND** the error identifies `Authentication:CustomAppId` without exposing credentials.

#### Scenario: Official provider cannot be labelled as custom direct auth

- **WHEN** `UseCustomAppId` is true and `CustomAppId` is the official Copilot Plugin client ID
- **THEN** configuration validation fails before Device Flow or serving begins
- **AND** the error directs the operator to disable `UseCustomAppId` for the official provider.

#### Scenario: User completes custom OAuth authorization

- **WHEN** custom Device Flow returns a complete access/refresh token response
- **THEN** the bridge atomically writes version 4 with the configured client ID and every
  returned token/deadline/scope field
- **AND** clears terminal rejection state.

#### Scenario: Version 4 obtains a Copilot lease

- **WHEN** AuthService receives a version-4 credential lease
- **THEN** it uses the GitHub access token directly as bearer at
  `https://api.githubcopilot.com`
- **AND** sends `Copilot-Integration-Id: copilot-developer-cli` while versions 1–3
  and compatible version 2 continue sending `vscode-chat`
- **AND** makes no request to `/copilot_internal/v2/token`.

#### Scenario: Existing credential survives upgrade

- **WHEN** a valid version-1, version-2, or version-3 file is loaded by the new binary
- **THEN** its version-specific exchange/direct behavior remains unchanged
- **AND** the file is not rewritten merely because version 4 exists.

#### Scenario: Provider setting changes while a credential exists

- **WHEN** the operator changes `UseCustomAppId` or `CustomAppId` without running
  `auth login`
- **THEN** the existing credential continues using and refreshing with its
  recorded issuer and version semantics
- **AND** the new setting controls only the next interactive login.

#### Scenario: Concurrent first use observes no credential

- **WHEN** multiple callers in one process request authentication before any credential
  exists
- **THEN** exactly one Device Flow runs and every waiter uses the version selected by
  the same startup configuration snapshot.

### Requirement: Project OAuth direct credentials rotate and recover safely

The system SHALL preserve and rotate the project OAuth App's expiring access token and
refresh token through CredentialService using the recorded client ID. A version-4
direct lease SHALL refresh before a known access deadline and SHALL perform no more
than one forced credential rotation and one exact authentication replay after a CAPI
authentication rejection. A non-refreshable rejected direct credential SHALL fail
terminally rather than replaying the same bearer.

#### Scenario: Known project access-token expiry approaches

- **WHEN** a version-4 access deadline enters the configured safety window
- **THEN** exactly one refresh operation obtains and atomically persists the rotated
  access token, refresh token, and deadlines before a caller receives the credential
- **AND** the refresh request uses the recorded project OAuth client ID without a client secret.

#### Scenario: Project refresh rotates the token pair

- **WHEN** GitHub accepts a version-4 refresh token and returns replacement access and
  refresh tokens
- **THEN** the new generation contains both replacement values
- **AND** the spent access and refresh tokens are no longer retained.

#### Scenario: Project refresh credential is rejected

- **WHEN** GitHub reports that the version-4 refresh token is invalid, expired, or revoked
- **THEN** the bridge preserves the last committed credential record, stops automatic
  refresh looping, and requires interactive login.

#### Scenario: Refreshable version 4 receives CAPI 401

- **WHEN** an authenticated CAPI endpoint returns 401 for the current refreshable
  version-4 direct lease
- **THEN** the bridge rotates the GitHub credential once and rebuilds the request with
  the newer direct lease
- **AND** sends no more than one exact authentication replay.

#### Scenario: Non-refreshable direct credential receives CAPI 401

- **WHEN** an authenticated CAPI endpoint returns 401 for a direct credential with no
  usable refresh token
- **THEN** the bridge marks that credential identity terminal and requires login
- **AND** does not resend the request with the same bearer.

#### Scenario: Version 4 receives ambiguous CAPI 403

- **WHEN** an authenticated CAPI endpoint returns the first 403 for a version-4 lease
- **THEN** the bridge obtains an already-newer or freshly rotated direct lease and
  sends at most one exact replay
- **AND** only a replayed 403 is classified as terminal policy or entitlement.

#### Scenario: Project direct replay preserves request semantics

- **WHEN** a POST carrying body bytes, routing headers, and a consumed retry budget
  crosses version-4 authentication recovery
- **THEN** both sends carry identical business bytes and headers while each uses the
  appropriate credential generation
- **AND** authentication recovery does not reset the transient retry budget.

#### Scenario: Concurrent login replaces the rejected provider version

- **WHEN** rejection recovery observes that another process replaced the rejected
  credential with a newer credential using different direct/exchanged semantics
- **THEN** the replacement is dispatched according to its own recorded version
- **AND** no Copilot Plugin GitHub token is sent directly to CAPI and no custom direct
  token is sent to the internal exchange endpoint.

## ADDED Requirements

### Requirement: Storage mode changes require explicit login

All server and standalone authentication readers and writers SHALL use the startup-selected Authentication.EncryptCredentials value. A file unreadable under that selection SHALL cause an actionable error naming the setting and instructing the operator to run auth login, without leaking credential contents or mutating the file. The system SHALL NOT automatically convert storage modes.

#### Scenario: Encryption disabled with an encrypted authority
- **WHEN** Authentication.EncryptCredentials is false and github_credentials.dat contains encrypted bytes
- **THEN** loading fails with an instruction to run auth login and the selected false setting
- **AND** the existing file remains byte-for-byte unchanged.

#### Scenario: Encryption enabled with a plaintext authority
- **WHEN** Authentication.EncryptCredentials is true and github_credentials.dat contains plaintext JSON
- **THEN** loading fails with an instruction to run auth login and the selected true setting
- **AND** the existing file remains byte-for-byte unchanged.

#### Scenario: Plaintext login and refresh
- **WHEN** encryption is disabled and login or refresh succeeds
- **THEN** the complete credential record is atomically committed as plaintext JSON
- **AND** subsequent status and lease reads can use it without a protector.

#### Scenario: Plaintext mode with only legacy encrypted inputs
- **WHEN** encryption is disabled, the authority is absent, and a legacy credential file exists
- **THEN** loading reports that the credential cannot be read and auth login is required
- **AND** no legacy credential is converted or deleted.

#### Scenario: Explicit login replaces an unreadable authority
- **WHEN** the operator runs auth login with a credential unreadable in the selected mode
- **THEN** the old file remains intact until successful authorization
- **AND** success atomically replaces it with a credential stored in the selected mode.

### Requirement: Offline credential operations do not validate the next login provider

Standalone credential status and logout SHALL use the configured storage encryption without requiring a valid next-login OAuth provider. Provider validation SHALL remain required before explicit login and server startup. Existing credentials SHALL retain their recorded issuer and version semantics.

#### Scenario: Invalid custom App with a readable credential
- **WHEN** UseCustomAppId is true and CustomAppId is blank while the stored credential matches the selected encryption mode
- **THEN** auth status can read the credential and auth logout can delete it
- **AND** explicit auth login and server startup reject the invalid next-login provider.
