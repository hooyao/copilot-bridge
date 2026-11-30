---
name: real-client-verify
description: >-
  Verify native or promised client compatibility using a real headless codex.exe
  or claude.exe through the bridge and the CLIENT'S OWN execution evidence.
  Use this WHENEVER you touched bridge code that affects a client
  (tool protocol, Codex /responses T1–T4, Claude /cc, routing, streaming, detectors),
  are about to ship/PR a fix, or say things like "test through real codex/claude",
  "verify this fix end to end", "does the client actually run the tool", "did the
  exec/tool call work". A bridge HTTP 200 and a green unit test are NOT proof and must
  never be reported as one: codex records the "incompatible payload" tool-router fatal
  ONLY in its own logs_2.sqlite while the bridge stays 200. Run the client on a task
  that hits the code path you changed, then read the client's log — that is the
  verdict. Do NOT skip this by claiming it "needs the desktop app" or "can't be
  headless"; it can, and this skill is how.
compatibility: >-
  Requires Windows, .NET 10, a built bridge, a live Copilot login, and real
  codex.exe and/or claude.exe. Uses the client's own logs for the verdict.
  Detailed credential staging and disposable recovery requirements are below.
metadata:
  author: cc-copilot-bridge
  version: "1.1"
---

# Real-client verify — the behavior flywheel

## Prerequisites

Windows + live Copilot login (an explicitly staged DPAPI-encrypted legacy
github_token.dat or purpose-built version-2 github_credentials.dat). Needs the built
bridge (dotnet build src/CopilotBridge.Cli) and the
real client exe: codex.exe (auto-found under %LOCALAPPDATA%\OpenAI\Codex\bin or
CODEX_EXE) and/or claude.exe (PATH or CLAUDE_EXE). The codex log reader is a .NET 10
file-based app (dotnet run scripts/read-codex-log.cs). If the encrypted credential
exists only beside an installed bridge, set
COPILOT_BRIDGE_TEST_CREDENTIAL_SOURCE_DIRECTORY to that directory; ServeProcess
stages only its raw legacy mirror. Direct-auth tests use the separate
COPILOT_BRIDGE_TEST_DIRECT_CREDENTIAL_SOURCE_DIRECTORY and accept only a purpose-built,
non-refreshable version-2 unified record (or build one from `gh auth token`); they
reject installed version-1 and refresh-bearing records before copying. Source files
are never modified. Custom OAuth success tests use
COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY and require a freshly
authorized, refreshable version-4 unified record with at least 30 minutes of access
lifetime remaining. Forced-refresh B14 instead requires a separately authorized,
single-use COPILOT_BRIDGE_TEST_CUSTOM_RECOVERY_CREDENTIAL_SOURCE_DIRECTORY containing
`.copilot-bridge-disposable-v4-recovery` with exact text
`single-use custom OAuth recovery credential`; never point it at an installed bridge
or the reusable B13 source, because GitHub rotation invalidates the copied token pair.

Apply the execution verdict to native or explicitly promised client/model
compatibility, including native Codex → GPT. Codex is a client; Copilot is the
backend, and the bridge forwards between them. A cross-family Codex → Grok
route has a passthrough-only contract: preserve requests, responses, tool fields,
and upstream errors. Verify that contract with wire-fidelity evidence rather
than requiring Grok to understand Codex-specific tools or finish a Codex task.
A faithfully forwarded upstream rejection is not a bridge compatibility defect.
Do not add field stripping or Codex emulation to force it to succeed. Grok's own
coding-agent compatibility is not currently planned. Shared pipeline changes
still require the real-client gates below on the native paths they affect.

For those compatibility paths, the bridge translates between a real agent client
(Claude Code, Codex CLI) and Copilot. **Correctness requires the client to parse and execute what
the bridge sends back — not by whether Copilot accepted what the bridge sent up.** A
`200` from the bridge means only the *upstream* was happy. This skill closes that gap:
drive the real client on a task that exercises the code you changed, then render the
verdict from the **client's own evidence**.

## Why this exists (the failure it prevents)

Three gpt-5.6 bugs shipped green — `Missing namespace for function_call`,
`Polymorphism_UnrecognizedTypeDiscriminator, agent_message`, and `exec invoked with
incompatible payload` — while the headless smokes passed. Both blind spots are baked
into this skill's two gates:

1. **Wrong task.** The smokes ran a trivial `echo … > f; cat f` task. That never
   reaches the namespaced-tool / multi-agent / custom-`exec` paths where the bugs
   lived. A task must exercise the path you changed.
2. **Wrong evidence.** The smokes asserted on the bridge trace + exit code + stdout
   canary. The `exec` fatal is a codex-internal router error recorded **only** in
   `~/.codex/logs_2.sqlite` — the bridge stayed 200 with `function_call` on the wire.
   Every asserted signal was green while exec was 100% broken. The verdict must come
   from the client's own dispatch log.

> One line: **a bridge 200 says nothing about whether the client could execute what
> the bridge sent back.** Read the client's log.

## The flywheel loop

```
        ┌─────────────────────────────────────────────────────────────┐
        │ 1. Integration: dotnet test --filter "Kind=ClientBehavior"  │
        │    → ServeProcess boots a REAL bridge subprocess (scenario   │
        │      appsettings, non-8765 port) and drives real codex/claude│
        │      on a PATH-EXERCISING task; writes a run manifest.       │
        └───────────────────────────┬─────────────────────────────────┘
                                    ▼
        ┌─────────────────────────────────────────────────────────────┐
        │ 2. Verdict (THIS skill): read each manifest → open the       │
        │    CLIENT's own log (codex logs_2.sqlite / claude transcript)│
        │    + the bridge trace → PASS / FAIL / INCONCLUSIVE.          │
        └───────────────────────────┬─────────────────────────────────┘
                        FAIL ▼                       ▲ PASS → ship
        ┌─────────────────────────────────────────────────────────────┐
        │ 3. Fix bridge code → 4. unit tests (from CONTRACT) →         │
        │    5. add an ApiContract captured-byte replay so it can never│
        │    silently regress → back to 1.                            │
        └─────────────────────────────────────────────────────────────┘
```

The dotnet layer is a **thin actuator**: it only proves the bridge came up, the client
ran to completion, and evidence was captured. It deliberately does NOT assert the tool
executed — that verdict is yours, from the client log. (Encoding the semantic verdict
in xUnit is exactly what shipped the three green-but-broken releases.)

## The two non-negotiable gates

Before you call native client compatibility verified, both must hold. If you cannot satisfy one, say so
and mark the leg **UNVERIFIED** — never dress a bridge 200 up as a pass.

### Gate 1 — the task must exercise the code path you changed
Map your change to a case that reaches it. `echo/cat` is fine for a plain-tool
regression but proves nothing about namespaced tools, multi-agent `agent_message`, or
custom `exec`. See `references/test-cases.md` for the taxonomy and which case hits
which path.

For CAPI lease-recovery changes, ordinary successful traffic does not hit the path.
Run the Debug-only forced-first-403 cases B6 (Codex `/responses`) and A6 (Claude
`/v1/messages`). The seam synthesizes exactly one pre-upstream 403 inside the real
authenticated-send loop; the replay must refresh/reuse a lease and go to live Copilot.
Apply the client-owned tool verdict as usual, plus the recovery evidence in
`references/evidence.md`.

### Gate 2 — the verdict comes from the CLIENT's own evidence
- **Codex** → PASS requires (a) a real tool round-trip on THIS run's **bridge trace** — a
  `function_call`/`custom_tool_call` and its matching `*_output` (the authoritative
  execution signal; the stdout canary alone is echo-able from the prompt), (b) **no**
  `aborted` in stdout, and (c) **zero** router fatals in the manifest-selected `logs_2.sqlite`
  (`[ERROR] codex_core::tools::router` / `incompatible payload` / `Missing namespace` /
  `Polymorphism_`). Read the exact `dispatchLogPath` with `scripts/read-codex-log.cs`.
  Current app-server cases isolate it with `CODEX_SQLITE_HOME`; older/shared-client cases
  may point at the real Codex home. The trace, not the log window, isolates execution.
- **Claude Code** → the behavior tests capture `--output-format stream-json --verbose`,
  so the manifest's `stdoutPath` carries the INTERMEDIATE assistant / `tool_use` /
  `tool_result` events (not just the final result envelope), cross-checked against the
  bridge trace. PASS requires: the turn completed (final result present, not an error)
  AND the `tool_use` → `tool_result` round-trip is present (in the stream-json transcript
  and/or on the wire) — not just a streamed 200.

A bridge-side 200 alone is **INCONCLUSIVE**, never PASS.

## How to run it

1. **Build the bridge** (JIT is fine — the flywheel launches a real `serve` subprocess,
   no AOT publish needed): `dotnet build src/CopilotBridge.Cli`.
2. **Run the behavior leg** for what you changed (they need live Copilot + the client
   exe; they are `[Trait("Category","Integration")]` so CI skips them):
   ```powershell
   dotnet test tests/CopilotBridge.Playground --filter "Kind=ClientBehavior"
   ```
   Target one case with an extra `FullyQualifiedName~` filter (e.g.
   `~CodexBehaviorTests`) while iterating.
   For a native distribution/default-setting check, set
   `COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY` to an already-published directory
   containing the bridge executable, updater, and appsettings. The
   `Codex_AstraDefaultPlaintextCollaboration_Xhigh_ExecutesChildToolsAndFollowup_ForVerdict`
   case launches that executable through the same isolated `ServeProcess` harness,
   leaves the collaboration option unforced, and records its path/SHA-256 in
   `binary.json`. It must prove the actual default path at xhigh effort, including
   projected upstream schemas, complete child tasks, matching tool outputs and
   the client's own dispatch log. A source/JIT run must not be described as a
   verification of a downloaded release binary. Installed bridges remain untouched.

3. **Render the verdict — for THIS run's manifests only.** The
   `tests/behavior-runs/manifests/` dir is **append-only**, so it accumulates every past
   run; do NOT scan all of it or you'll report a stale failure (or an old model/scenario)
   as the current verdict. Use only the manifests this invocation produced: each behavior
   test prints its `[manifest] <path>` line to the test output, so read those exact paths;
   or, equivalently, select the manifest files whose mtime is after this run started
   (e.g. the newest N for the cases you ran). For each such manifest: read it, then read
   the client's own evidence it points at — for codex, run the log reader against the
   manifest's exact `dispatchLogPath`, windowed by `dispatchSinceUnix` and
   `dispatchUntilUnix`. Do not substitute a guessed `CODEX_HOME` or real-home path; the
   current app-server harness uses isolated `CODEX_SQLITE_HOME`. The per-run trace remains
   authoritative for execution — see `references/evidence.md`:
   ```powershell
   dotnet run .claude/skills/real-client-verify/scripts/read-codex-log.cs -- "<dispatchLogPath>" <dispatchSinceUnix> <dispatchUntilUnix> "<out.txt>"
   ```
   then Read `<out.txt>`. Apply the Gate-2 rubric. Details + exact field names:
   `references/evidence.md`.

## When to reach for the in-process harness instead

`ServeProcess` (subprocess) is the faithful default — it exercises the real CLI args +
appsettings binding + routing validation. The older in-process `BridgeFixture` boots
the bridge inside the test host; it is faster but bypasses those layers. Use the
subprocess path for anything touching config/routing/startup; the in-process fixture
is fine for a pure translation check. The captured-byte **ApiContract** suite
(`Kind=ApiContract`) is the complementary net: it replays real client bytes and
asserts exact wire shape — that is where a fixed bug becomes a permanent regression
guard (step 5). See `references/flywheel.md`.

## Reference files

- `references/flywheel.md` — the loop in depth: fix-vs-rescope decisions, the
  unit↔integration cadence, and how each live failure becomes both a bridge fix and a
  permanent `ApiContract` replay.
- `references/test-cases.md` — the preset case taxonomy (plain-markdown prompts +
  expected client-side evidence) across the three routes: CC-native `/cc`, Codex
  `/codex`, and CC→gpt. This is where you pick a case that satisfies Gate 1.
- `references/evidence.md` — reading each client's own evidence: the codex
  `logs_2.sqlite` schema + the reader, the claude transcript, the four-file bridge
  trace, and the exact failure signatures.
- `references/models.md` — the latest-models-only policy and how to bump the id under
  test when Copilot ships a newer model (catalog work stays in `copilot-model-sync`).

## Guardrails distilled

- **Real client, not a fixture / replay / 200** for a verification the user asked for.
- **Task must hit the changed path** — echo/cat proves nothing about namespaced /
  multi-agent / custom-exec.
- **Verdict = the client's own log** — codex `logs_2.sqlite`, claude transcript — not
  the bridge trace or exit code.
- **Never bind 8765** — `ServeProcess` picks a free high port; the user's real bridge
  owns 8765.
- **A green bridge audit is INCONCLUSIVE, not PASS.**
- **Auth recovery needs a forced rejection** — successful traffic alone never proves
  the 403 refresh/replay path ran.
- **If you can't run the real client, STOP and mark it UNVERIFIED** — don't reflexively
  claim a path "can't be tested." Most paths are headless-reproducible via `codex exec` /
  `claude.exe`. The exceptions are the desktop-only multi-agent shapes (`agent_message`,
  namespaced collaboration tools) that `codex exec` does not emit — those are still
  covered, by the `ApiContract` captured-byte replays of the real bytes, not by a live
  CLI run. Pick the right harness for the path (see `references/test-cases.md`); never
  skip a path entirely.
