## Automated contracts

- `dotnet test CopilotBridge.slnx --filter "Category!=Integration" --no-restore`: 2033 passed, zero failures or skips. Playground has no matching offline tests.
- New contracts cover all four credential versions in encrypted/plaintext modes, both mode-mismatch directions, preservation of unreadable originals, legacy-file refusal in plaintext mode, secret-free malformed-JSON errors, login success/failure, and plaintext refresh rotation.
- Mutation checks detected an omitted-key default changed to false (one failing binding contract) and removal of the plaintext write bypass (seven failing persistence/lifecycle contracts). Source was restored before the full passing suite.

## Isolated executable checks

Ran the built CLI from a temporary directory containing only executable dependencies, an isolated configuration, and synthetic credential fixtures. No live credentials or running bridge were changed.

- Plaintext `auth status` succeeds with encryption disabled.
- Real Windows DPAPI fixture loads with encryption enabled or the option omitted.
- Both mismatch directions return an error naming the selected setting and `auth login`, with the original file unchanged.
- `auth whoami`, `debug list-models --all`, and `serve` also report the selected mismatch before network authentication. The scratch server uses a non-8765 port and auto-update is disabled.
- `auth logout` succeeds with encryption disabled and an unreadable encrypted fixture, deleting it without a parse requirement.
- Command output contains no synthetic access or refresh token.

## Real-client shipping gate

`Codex_PlaintextCredential_DirectLeaseCompletesComplexToolChain_ForVerdict` passed
with the official reviewed Codex 0.153.4 binary and its matching code-mode host.
The isolated bridge staged a validated non-refreshable version-2 GitHub CLI OAuth
credential as plaintext and set `Authentication.EncryptCredentials=false`; the real
client used the stock `gpt-5.6-sol` to `gpt-6-astra` route.

Verdict: **PASS**. The run had 6 unique `custom_tool_call`/matching-output pairs,
successful program execution, independent assertions, and a final report containing
sum 26, sum of squares 204, and the confirmation canary. The isolated client-owned
SQLite window contained 236 rows and zero router/dispatch fatals, ERROR rows, or retries.

Evidence is retained locally in manifest
`codex-plaintext-credential-20261130-044535-343.json` under
`tests/behavior-runs/manifests/`, with its trace, stdout, and exact dispatch-log path/window.
Earlier setup attempts failed because the reviewed binary or its code-mode host was
missing. Their green actuator result was not accepted as execution proof; the final
run above is the passing verdict.

This is an at-rest storage feature, with no client wire-protocol changes. Native AOT
publication is validated by the PR/release workflows rather than this JIT client run.

The reviewable, sanitized manifest and tool-output/log digest are committed in
[client-execution-evidence.json](client-execution-evidence.json). The original raw
manifest, trace, stdout, and SQLite database remain local. The referenced CI run
passed Debug/unit checks and Native AOT publication on all four supported targets.

The offline-provider review fix was checked in both storage modes: status and logout
succeeded with a blank custom App ID, while explicit login and server startup still
rejected it. The two new regression cases were mutation-checked by restoring provider
validation to the standalone constructor and observing both fail. After restoring the
fix, all 2033 non-integration tests passed and the real-client gate above was rerun.
