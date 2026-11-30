# auth-token-lifecycle Specification

## Purpose
Define the secure, bounded lifecycle for the persisted GitHub OAuth credential
and the short-lived Copilot bearer/endpoint lease, including compatibility,
rotation, replay, concurrency, Native AOT, and secret-free diagnostics.
## Requirements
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

### Requirement: Credential management is an independent service

The system SHALL encapsulate paths, encryption, migration, version dispatch, OAuth
login, refresh, terminal rejection, status, and logout inside `CredentialService`.
Callers SHALL request an immutable credential lease and SHALL NOT read files, decrypt
records, infer providers, or choose migration sources.

#### Scenario: AuthService needs a credential

- **WHEN** `AuthService` constructs a Copilot lease
- **THEN** it obtains the current credential lease only through CredentialService.

#### Scenario: CLI requests status or logout

- **WHEN** authentication CLI commands inspect or delete credentials
- **THEN** they call CredentialService and never enumerate credential paths themselves.

#### Scenario: Logout encounters unreadable credential bytes

- **WHEN** the operator runs `auth logout` while any current or legacy credential file
  cannot be decrypted or parsed
- **THEN** CredentialService deletes every exact credential path without requiring a
  successful load first.

### Requirement: Working legacy credentials are preserved until terminal rejection

A migrated version-1 credential SHALL continue its existing proactive/reactive refresh
contract and SHALL NOT trigger interactive login merely because a newer version exists.
Only typed terminal rejection SHALL require replacement login; transient failures SHALL
preserve the credential.

#### Scenario: Migrated legacy credential remains accepted

- **WHEN** GitHub and Copilot continue accepting version 1
- **THEN** bridge requests continue without login or format replacement.

#### Scenario: Refreshable version 1 approaches expiry

- **WHEN** its access deadline enters the safety window
- **THEN** CredentialService rotates and atomically rewrites version 1 with all new state.

#### Scenario: Version 1 is terminally rejected

- **WHEN** GitHub rejects it and no bounded refresh can recover
- **THEN** CredentialService preserves the file, marks that identity terminal in-process,
  and returns an actionable login-required error without automatic Device Flow.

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

### Requirement: GitHub access tokens refresh before expiry
The system SHALL refresh a version-1 or version-3 Copilot Plugin access token with the OAuth
refresh-token grant before a known access-token deadline, using a safety margin, and
SHALL atomically persist the rotated access token, refresh token, and deadlines before
making the new credential visible to callers. Version 3 SHALL use the client ID recorded
in the credential; version 1 SHALL retain its historical implicit provider mapping.

#### Scenario: Known access-token expiry approaches
- **WHEN** a caller needs GitHub authentication and the stored version-1 or version-3 access token is inside the configured refresh safety window
- **THEN** exactly one refresh operation obtains and persists the rotated credential before the caller receives an access token

#### Scenario: Credential remains outside the refresh window
- **WHEN** a caller needs GitHub authentication and the stored version-1 or version-3 access token is not near a known expiry
- **THEN** the system reuses it without an OAuth refresh request

#### Scenario: Refresh token is expired or rejected
- **WHEN** the refresh-token grant fails because the refresh token is invalid, expired, or revoked
- **THEN** the system preserves the last persisted credential, stops automatic refresh looping, and returns an actionable error requiring `auth login`

#### Scenario: Refresh response omits the rotated refresh token
- **WHEN** a refresh grant returns a new access token without the replacement refresh token that GitHub's rotation contract requires
- **THEN** the system commits the new access-token generation as non-refreshable and does not retain the spent prior refresh token

#### Scenario: Refresh service is transiently unavailable
- **WHEN** a refresh attempt receives a rate-limit response, server error, timeout, or other transient transport failure
- **THEN** the system preserves the committed credential, does not require interactive login, and allows the bounded timer/request retry policy to try again later

### Requirement: GitHub 401 recovery is bounded and classified
The system SHALL treat a GitHub API or exchanged token-path `401 Bad credentials`
response as rejection of the credential used for that call. If an exchanged
version-1 or version-3 credential has a refresh token, it SHALL perform at most one
credential refresh and one replay of the failed GitHub call; otherwise it SHALL report
that interactive GitHub login is required. Version 3 SHALL use its recorded OAuth
client ID for that refresh.

#### Scenario: Token exchange rejects a refreshable GitHub access token
- **WHEN** `/copilot_internal/v2/token` returns 401 for the current GitHub access token and the credential has a refresh token
- **THEN** the system rotates the GitHub credential once and retries the token exchange once with the new access token

#### Scenario: GitHub rejects a legacy access token
- **WHEN** a GitHub call returns 401 for a legacy raw token with no refresh token
- **THEN** the system does not retry indefinitely and reports that the stored GitHub credential is invalid and interactive login is required

#### Scenario: GitHub user lookup rejects a direct credential

- **WHEN** `/user` returns 401 for a version-2 direct credential
- **THEN** the system marks that credential identity terminal and requires `auth login`
  without attempting a Copilot Plugin refresh grant.

#### Scenario: Replayed GitHub call is also unauthorized
- **WHEN** the single replay after credential refresh also returns 401
- **THEN** the system surfaces the second response as a terminal authentication failure without another refresh or replay

### Requirement: Credential rotation is safe under concurrency and failure
The system SHALL single-flight refreshes and first-use login within a process and coordinate credential mutation across processes sharing the single authoritative path. Mutation SHALL re-read the authoritative record after acquiring the cross-process lock and SHALL leave the prior complete record recoverable if persistence fails. The authoritative path lock SHALL remain at a stable filesystem identity after release and credential deletion. The historical v2 lock SHALL be acquired only when a legacy credential input or that lock already exists; once created, it SHALL remain at a stable filesystem identity.

#### Scenario: Concurrent requests detect the same expiry
- **WHEN** multiple callers in one process concurrently request authentication for an expiring credential
- **THEN** one caller performs the refresh and all callers receive the same committed credential generation

#### Scenario: Two bridge processes share a rotating credential
- **WHEN** two processes attempt to refresh the same credential generation
- **THEN** only one consumes that refresh token and the other reloads and uses the newly committed generation instead of treating the spent token as a login failure

#### Scenario: A legacy file reappears while refresh waits for the unified lock

- **WHEN** an older bridge recreates a legacy credential file after refresh has loaded the unified authority but before it acquires the unified mutation lock
- **THEN** refresh reloads only `github_credentials.dat` while holding that lock and does not re-enter migration or self-deadlock
- **AND** a later unlocked load removes the residual legacy file.

#### Scenario: Process stops during rotation
- **WHEN** writing or replacing the refreshed credential fails before commit
- **THEN** the previously committed credential file remains readable and no partially written record becomes authoritative

#### Scenario: Fresh login replaces the observed generation
- **WHEN** a process reports rejection for credential instance A after another process has committed fresh-login instance B with the same generation number
- **THEN** the process reloads and uses instance B without rejecting it or consuming its refresh token

#### Scenario: Fresh login races an older refresh
- **WHEN** interactive login and refresh of the prior credential attempt to commit to the same authoritative path concurrently
- **THEN** both writers use the same path-scoped lock so the fresh login remains authoritative and the older refresh cannot overwrite it afterward

#### Scenario: Logout races a refresh
- **WHEN** logout deletes credentials while another process is refreshing the authoritative file
- **THEN** deletion holds the authoritative lock and, when legacy state exists, the historical lock until the new file and both migration inputs are removed, and the older refresh cannot recreate a credential after logout

#### Scenario: Another process acquires a released credential lock
- **WHEN** one process releases an authoritative or pre-existing historical credential mutation lock and another process later acquires that path
- **THEN** the lock file was not unlinked or recreated, so every contender synchronizes on the same filesystem object

#### Scenario: Credential-free lookup does not introduce historical state
- **WHEN** neither the unified credential, either legacy credential input, nor the historical v2 lock exists
- **THEN** checking authentication returns no credential without creating `github_credentials.v2.dat.lock`

#### Scenario: First login on a fresh installation avoids the historical lock
- **WHEN** the first login saves a unified credential and no legacy credential input or historical v2 lock exists
- **THEN** the credential is committed under the authoritative lock without creating `github_credentials.v2.dat.lock`

### Requirement: Copilot bearer and endpoint form one lease
The system SHALL publish each Copilot bearer together with its API base URL, local refresh deadline, hard-expiry diagnostic, and generation as one immutable lease. Callers SHALL never combine a token from one lease with the endpoint from another.

#### Scenario: Background refresh changes the endpoint snapshot
- **WHEN** a refresh publishes a new Copilot token while another request is resolving authentication
- **THEN** each request uses the token and API base URL from one lease generation

#### Scenario: Server and local clocks differ
- **WHEN** the token response contains `refresh_in` and an absolute `expires_at` that disagrees with the local clock
- **THEN** refresh scheduling uses a receipt-time-relative deadline derived from `refresh_in` with a safety margin while retaining the server expiry only for diagnostics

### Requirement: Authentication observability never reveals credentials

The system SHALL record secret-free authentication lifecycle events sufficient to
distinguish credential format and migration outcome, GitHub credential failure, GitHub
refresh failure, direct or exchanged Copilot authentication, a recoverable first CAPI
401/403 rejection, a successful authentication replay, and terminal authentication,
policy, quota, or rate-limit outcomes. A first 403 SHALL NOT be labelled definitive
policy/entitlement before the bounded fresh-lease replay completes. CLI diagnostics and
logs SHALL NOT emit an access token, refresh token, Authorization header, token prefix,
token-derived identifier, hash, or decrypted credential payload.

#### Scenario: Migration completes

- **WHEN** a legacy file is migrated and deleted
- **THEN** logs name only source format, destination version, and outcome.

#### Scenario: Status is requested

- **WHEN** the operator runs `auth status`
- **THEN** it reports the single authoritative path and version-owned metadata without
  exposing credential material.

#### Scenario: Authentication refresh succeeds

- **WHEN** a GitHub or Copilot token refresh completes
- **THEN** logs identify the credential layer, trigger, outcome, expiry timing, and API host without any credential bytes.

#### Scenario: First CAPI 403 begins bounded recovery

- **WHEN** CAPI returns the first 403 for lease generation N
- **THEN** logs identify status 403, generation N, and the one replay attempt
- **AND** do not yet label the account definitively policy-ineligible.

#### Scenario: Direct CAPI 401 requires login before replacement

- **WHEN** a version-2 direct lease receives 401 and replacement acquisition terminates
  with a login-required error
- **THEN** logs record the rejection and terminal authentication outcome
- **AND** do not claim that refresh, replacement, or replay occurred.

#### Scenario: CAPI 403 persists after replay

- **WHEN** the refreshed/reused lease replay also returns 403
- **THEN** logs classify the second response as terminal policy/entitlement after authentication replay without exposing either lease.

#### Scenario: Copilot status is requested

- **WHEN** the operator runs `auth copilot-status`
- **THEN** the command reports status, expiry, mode, and API base URL without printing
  any portion of the Copilot bearer.

#### Scenario: Authentication fails terminally

- **WHEN** refresh or token exchange cannot recover
- **THEN** the operator-facing error identifies whether GitHub login, Copilot bearer acquisition, account policy, or quota requires action without embedding secrets.

#### Scenario: Hosted authentication lifecycle is logged

- **WHEN** the bridge constructs hosted services and performs startup authentication
- **THEN** startup and authentication lifecycle events reach the full rolling log rather than a disposed bootstrap logger.

### Requirement: Authentication changes remain Native AOT and cross-platform compatible
The credential records, OAuth requests, and responses SHALL use source-generated JSON metadata and the existing runtime OS dispatch when encryption is enabled. The change SHALL add no reflection-based serialization, runtime-loaded assembly, or unguarded platform-specific API call.

#### Scenario: Native AOT build reads a versioned credential
- **WHEN** a published Native AOT binary loads, refreshes, and persists the credential on a supported OS
- **THEN** serialization succeeds through registered JSON metadata and the record follows Authentication.EncryptCredentials: DPAPI on Windows or the derived-key protector on Linux/macOS when true, plaintext JSON when false, with owner-only file permissions on Unix in both modes

### Requirement: Copilot CAPI authentication rejection triggers one safe replay

The system SHALL classify the first 401 or 403 from an authenticated Copilot CAPI
endpoint against the exact bearer/endpoint lease generation used for that request.
For an exchanged version-1 or version-3 lease, it SHALL obtain an already-newer or freshly minted
lease, rebuild the request, and replay it at most once. For a direct version-2 lease,
401 SHALL terminally reject the persisted credential without replaying the same bearer,
while 403 SHALL remain ambiguous and MAY republish that direct lease for one bounded
policy/authentication replay. Any replay SHALL preserve the original request body bytes,
non-authentication headers and semantics, shared transient-retry accounting, and
per-send timeout behavior.

One authentication replay SHALL be the total bound even when the two sends return
different rejection statuses. A replayed 401 SHALL be terminal authentication
failure; a replayed 403 SHALL retain terminal policy/entitlement meaning. Statuses
other than 401/403 SHALL NOT enter this lease-rejection replay.

#### Scenario: Current exchanged Copilot bearer receives 401

- **WHEN** `/v1/messages`, `/responses`, `/models`, or `/v1/messages/count_tokens`
  returns 401 for the current exchanged version-1 lease
- **THEN** the system disposes that response, rejects the used generation, obtains its replacement, and sends one exact replay.

#### Scenario: Current direct Copilot credential receives 401

- **WHEN** an authenticated CAPI endpoint returns 401 for a version-2 direct lease
- **THEN** the system marks the persisted credential identity terminal and requires
  `auth login`
- **AND** does not resend the request with the same rejected bearer.

#### Scenario: Ordinary caller races a direct terminal transition

- **WHEN** a direct 401 marks credential identity A terminal while any lease generation
  for A remains in the process cache
- **THEN** the transition invalidates every cached generation for A
- **AND** the lock-free reuse path checks terminal identity before returning a direct
  bearer.

#### Scenario: Stale rejection follows a terminal current credential

- **WHEN** current credential B has already been marked terminal and a rejection for
  older credential A arrives later
- **THEN** A does not overwrite B's terminal identity, return a cached lease for B, or
  make B usable again.

#### Scenario: Current Copilot bearer receives ambiguous 403

- **WHEN** an authenticated CAPI endpoint returns 403 for the current lease
- **THEN** the system treats the first refusal as ambiguous bearer-or-policy state
- **AND** rejects the used generation, obtains its replacement, and sends one exact replay without requiring a bridge restart.

#### Scenario: Another caller already refreshed the rejected generation

- **WHEN** a request reports 401 or 403 for generation N after generation N+1 has already been published
- **THEN** the system reuses generation N+1 for the one replay without issuing a redundant token exchange.

#### Scenario: Refreshed request remains forbidden

- **WHEN** the one replay after a first 403 also returns 403
- **THEN** the system returns that second response as terminal policy/entitlement
- **AND** performs no further refresh or replay.

#### Scenario: Rejection statuses change across sends

- **WHEN** the first and replayed responses are any sequence of 401 and 403
- **THEN** the system performs no more than one lease refresh/reuse and two authenticated sends total.

#### Scenario: Non-authentication status is unchanged

- **WHEN** Copilot returns 400, 402, 429, a validation response, or another status outside 401/403
- **THEN** the authentication replay mechanism does not resend the request or reinterpret that status as token rejection.

#### Scenario: Replay preserves the request contract

- **WHEN** a POST request carrying body bytes, vision/beta/header overrides, and a consumed transient-retry budget crosses a 401 or 403 replay
- **THEN** both sends carry identical business bytes and headers while each uses its own lease-paired bearer/endpoint and per-send header timer
- **AND** the authentication replay does not reset the transient-retry budget.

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

### Requirement: Project OAuth direct authentication is proven before publication

The project SHALL NOT report or publish the independent OAuth authentication change as
verified until the custom App credential reaches live Copilot through a real headless
client and both Windows Native AOT executables have been produced.

#### Scenario: Real Codex exercises version 4

- **WHEN** a real Codex client performs a multi-step tool task through a bridge
  subprocess using a freshly authorized encrypted version-4 credential
- **THEN** the trace contains a matching tool call/output round trip and direct
  credential-version-4 lifecycle evidence
- **AND** client stdout contains no abort and its dispatch log contains zero router or
  incompatible-payload fatal rows.

#### Scenario: Real Codex exercises version-4 rejection recovery

- **WHEN** a real Codex client performs a complex tool task while the bridge injects
  the first CAPI 403 using a separately authorized, marker-confirmed, single-use
  refreshable version-4 credential source
- **THEN** the bridge rotates that credential with its recorded client ID and sends one
  successful authentication replay to live Copilot
- **AND** the client completes the tool round trip with no abort or dispatch fatal
- **AND** the harness rejects installed or reusable success-test credential sources for
  this rotation-consuming scenario.

#### Scenario: Native AOT artifacts are published

- **WHEN** verification is green on Windows
- **THEN** Release win-x64 Native AOT publication produces both `copilot-bridge.exe`
  and `copilot-updater.exe`
- **AND** the bridge binary contains no OAuth client secret.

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
