# Context windows, 1M, and Sonnet/Haiku routing

> **2026-09 current status:** This account's Copilot `/models` exposes only
> `claude-opus-5.5` on `/v1/messages`. A live 677,409-input-token request
> succeeds with and without `context-1m-2025-08-07`, confirming native 1M
> context. Claude Code's official `claude-opus-5-5` id normalizes to Copilot's
> dotted id. Every older Claude profile id below returned
> `400 model_not_supported` in the September liveness sweep and is no longer
> in `ModelProfileCatalog`. The older Sonnet/Haiku experiments in this document
> are preserved as dated protocol research, not current availability claims.

> Why the bridge can route Sonnet/Haiku correctly but **cannot** make Claude
> Code "know" a model's context window from a *response*, what actually happens
> when a user enables 1M on a model Copilot caps at 200k, and how a user can
> preserve 1M after `--resume` via two client env vars. Grounded in live
> experiments against `claude.exe` 2.1.159 + Copilot Enterprise; the resume
> mechanism (§5) is re-grounded against the **running 2.1.216 binary** — the
> decompiled source (`Q:\MyProjects\claude-code-sourcemap`) is 2.1.88/2.1.159 and
> is stale for the window-decision logic, so §5 was reverse-engineered from the
> shipped exe.

## TL;DR

- **The context window is decided 100% client-side**, before the request is
  sent. No *response* the bridge returns changes it — but two optional native
  client env vars can make Claude Code grant 1M and keep it across `--resume`
  (see §5). The connection command preserves rather than selects those values.
- **Plain Sonnet/Haiku already works perfectly**: Claude Code uses 200k, Copilot
  base is 200k (4.5 / haiku) or 1M (sonnet-4.6, re-probed). No special handling
  needed for the plain path. (Once the fix env vars from §5 are installed, plain
  `sonnet-4.6` — being a `native_1m` model — is assigned 1M by Claude Code rather
  than 200k, matching what Copilot serves; plain haiku stays 200k, which is
  correct.)
- **`haiku[1m]` is a client-side trap**: Claude Code believes
  1M, but haiku-4.5 really is 200k on Copilot. This **degrades gracefully on
  its own** — when the conversation overfills 200k, Copilot returns a `prompt is
  too long` error that Claude Code already self-heals on. The bridge just strips
  the now-meaningless `context-1m` beta on the way out for that profile.
  (sonnet-4.5 was the other model in this category until Copilot retired it in
  the 2026-07 reconciliation.)
- **`sonnet-4.6[1m]` works**: Copilot upgraded sonnet-4.6 to native 1M ctx
  (re-probed 2026-06-05; an 851k-token prompt returns 200). The profile no
  longer carries a `context-1m-*` strip, so Claude Code's 1M belief is honored
  end-to-end without any model swap.
- **Opus 1M works**: `opus-4.6[1m]` / `opus-4.7[1m]` / `opus-4.8[1m]` / `opus-5[1m]`
  are all identity passthrough — Copilot serves 1M on the base id natively
  (opus-4.8 always did; opus-4.6/4.7 base ids were upgraded to 1M and their
  dedicated `-1m` / `-1m-internal` variants retired in the 2026 reconciliation;
  opus-5 probed 2026-07 — a 677k-token prompt returns 200 with and without the
  beta, `ModelProfileProbe.Opus5_LargePrompt_ProbeOneMillionContextSupport`). No
  model swap, no beta strip; Claude Code's 1M belief is met by the base model.
  **Both sides are confirmed for opus-5**: server-side by that probe, and
  client-side by the bundled capability table in `claude.exe` 2.1.220, whose
  `claude-opus-5` entry carries `context:{window:1e6, native_1m:!0,
  supports_1m_beta:!0, supports_1m_suffix:!0}` — so branch ③ applies once the §5
  env vars are set, and the `[1m]` suffix (branch ①) works too. Checking only the
  Copilot side would have been insufficient: the window is a **client** decision
  (§1), so a model Copilot serves at 1M still renders as 200k if the client's
  bundled table lacks `native_1m`.
- **Resume now keeps 1M**: on 2.1.216 the window comes from a bundled
  `native_1m` capability gated on the request being first-party, so a bridge base
  URL reverts to 200k after `--resume`. A user can opt in by setting
  `_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL=1` and choose the companion telemetry
  and timeout settings explicitly (see §5). `config claude-code` preserves that
  choice. No `[1m]` suffix is needed; the transcript model stays clean. See §5.
- **Codex Sol Fast is 1M-class on Copilot**: the internal-only
  `gpt-5.6-sol-fast` id advertises 1,050,000 total / 922,000 prompt / 128,000
  output tokens, and a real Codex-shaped request reported 310,465 input tokens
  with HTTP 200. Select it explicitly; it is absent from the official Codex
  catalog and the bridge does not invent a model-catalog entry for it.
- **Astra shares its total window between input and output.** The 2026-12-15
  Copilot catalog reports 1,050,000 total / 1,050,000 prompt / 128,000 output
  for `gpt-6-astra`. Each maximum independently fits the shared window. The
  direct entry and the fresh-install `gpt-5.6-sol -> gpt-6-astra` alias receive
  1,050,000 for both context fields. The 85% ceiling rounds down to 892,000
  for auto-compaction, leaving 158,000 for output and other history growth.
  Missing, non-positive, or individually oversized limits still preserve the
  direct baseline and hide cross-model aliases in a validated catalog.
- **GPT-6 Luna and Sol use Copilot's 1M-class deployment**: live Copilot reports
  1,000,000 total / 872,000 prompt / 128,000 output for both exact ids, and a
  real Codex-shaped 310,101-token request succeeded. Their reviewed official
  Codex resources are supplemented into older `/codex/models` baselines, then
  the ordinary projector publishes 1,000,000 for both context fields and an
  728,000-token auto-compact threshold.
- **GPT-6.1 Sol is a separate live Responses id**: Copilot's `/models` advertises
  1,050,000 total / 922,000 prompt / 128,000 output for exact `gpt-6.1-sol`.
  The bridge has an exact request profile and `/responses` route, and a reviewed
  complete official Codex resource supplements client catalogs that omit the id.
  With validated live limits, `/codex/models` advertises 1,050,000 total context
  and a 778,000-token auto-compact threshold. These limits are discovery metadata;
  the targeted wire probes established request-shape support, not a near-limit
  prompt admission test. No client instructions are inferred from Copilot metadata.
- **MAI-Code 1.1 Flash replaces the retired picker id**: Copilot advertises
  `mai-code-1.1-flash` on `/responses` with 256,000 total / 128,000 prompt /
  128,000 output tokens. The exact `mai-code-1-flash-picker` id now returns 400
  for this integrator. These are discovery limits; no near-limit admission test
  was run, and the bridge does not invent client catalog instructions for MAI.
- **2026-10-27 additions:** `gpt-5.4-nano` reports 400,000 total / 272,000
  prompt / 128,000 output; `mai-code-2-flash` reports 1,050,000 total /
  922,000 prompt / 128,000 output. Both support explicit-id inference; neither
  currently has a complete official Codex picker resource to supplement.
  `gpt-6.1-terra` reports 1,000,000 total / 1,000,000 prompt / 128,000 output,
  so `/codex/models` projects 1,000,000 total context and an 850,000-token
  compaction threshold. These values come from discovery metadata.

- **2026-12-14 addition:** `gpt-6.3-astra` reports 1,050,000 total /
  1,050,000 prompt / 128,000 output. The bridge projects 1,050,000 context
  and maximum context with auto-compaction at 892,000. On 2026-12-15 Codex
  0.178.0-alpha.5 reported 997,500 effective tokens (95%) during a live
  multi-tool task, up from 258,400. A separate replay of captured Codex
  bytes with extra user text completed with 901,691 input tokens. The exact
  admission ceiling remains untested. The pinned resource requires Codex 0.177.0.

- **2026-11-18 additions:** exact `gpt-6.2-astra` and `gpt-6.2-sol` both report
  1,050,000 total / 1,050,000 prompt / 128,000 output. Both receive the same
  1,050,000 context and 892,000 compaction threshold as GPT-6.3 Astra.
  The complete official resources require Codex 0.166.0 and their
  live picker efforts exclude rejected Ultra. `gpt-5.6-luna-utility` and
  `mai-code-2` report coherent 1,050,000 / 922,000 / 128,000 limits but have no
  complete official picker resource; explicit-id execution is verified without
  synthesizing context or compaction metadata. These are discovery hints, not
  near-limit admission results. The same run confirmed `gpt-5.4`,
  `gpt-5.4-mini`, `gpt-5.5`, `gpt-5.6-terra`, and `gpt-5-mini` retired by exact
  `model_not_supported` responses; their former capacities are historical.
  Grok 4.6/4.7 advertise 500,000 / 372,000 / 128,000; recorded backend facts
  do not imply a Codex picker resource or a bridge inference route.

**2026-12-15 discovery** reported 1,000,000 total, 936,000 prompt and 64,000
output tokens for Gemini 4 Carbon. Interactions accepted 64,000 and rejected
64,001 on a minimal body and the captured Antigravity turn. The adapter caps
only larger Carbon Interactions requests. Hydrogen and Neon report 1,048,576
total, 983,040 prompt and 65,536 output tokens. Native Gemini discovery uses
the prompt and output limits for the selected model. Pi gets the context
window and output limit for each discovered ID.

## 1. Where the context window comes from — the client, not the server

Claude Code computes the window in `getContextWindowForModel(model, betas)`
(`utils/context.ts`). For a bridge user (`USER_TYPE !== 'ant'`, custom base URL)
the decision collapses to:

1. `has1mContext(model)` — does the model string literally contain `[1m]`? →
   **1,000,000**. Checked **first**, before everything below.
2. `getModelCapability(model)` — reads `max_input_tokens` from `/v1/models`. This
   is the "context window as a response parameter" one might hope to use, but it
   is **dead for bridge users**: `isModelCapabilitiesEligible()` requires
   `USER_TYPE === 'ant'` **and** a first-party Anthropic base URL.
   `refreshModelCapabilities()` returns early before it even fetches.
3. Otherwise → **200,000** default.

> **2.1.216 update:** the running client adds a step between 1 and 3 — a
> `native_1m` **capability** branch (from a bundled model table) gated on the
> request being first-party. It changes the resume story, not this section's
> response-side conclusion. §5 has the full 2.1.216 decision path; §1's point —
> that no *response* the bridge returns sets the window — still holds.

**Empirical confirmation (claude.exe 2.1.159):** running a plain
`claude-sonnet-4.6` turn, the bridge sees **zero** `/v1/models` requests — Claude
Code never fetches it. And `--output-format json` reports
`modelUsage.<model>.contextWindow` directly:

| Selection | `contextWindow` Claude Code reports |
| --- | --- |
| `sonnet` / `haiku` (plain) | `200000` |
| `sonnet[1m]` / `haiku[1m]` | `1000000` |
| `opus[1m]` | `1000000` |

> Consequence: the bridge **cannot** tell Claude Code a window. Returning 200k in
> `/cc/v1/models` (which the bridge already does, honestly) is ignored; and even
> if it weren't, the `[1m]` check (step 1) sits in front of it.

How `[1m]` reaches the wire: `parseUserSpecifiedModel` keeps `[1m]` on the
*internal* model string (→ window + the `context-1m-2025-08-07` beta via
`getAllModelBetas`), then `normalizeModelStringForAPI` **strips `[1m]` before the
request**. So the bridge only ever sees a bare model id plus the `context-1m`
beta — never `[1m]`. The shipped routing locations key on exactly that signal.

## 2. Historical 2026-07 Copilot snapshot

From Copilot's `/models` (projected through `/cc/v1/models`):

| Model | `max_input_tokens` per `/models` | Actually serves (probed) |
| --- | --- | --- |
| `claude-haiku-4.5` | 200000 | 200k (probed: 212k → `prompt is too long`) |
| `claude-sonnet-4.6` | 1000000 | **1M (probed: 851k → 200 OK)** |
| `claude-sonnet-5` | 1000000 | **1M (probed: 677k → 200 OK)** |
| `claude-opus-4.6` / `4.7` (base) | 1000000 | **1M (2026 re-probe: 639k / 677k → 200 OK)** |
| `claude-opus-4.8` (base) | 1000000 | **1M (probed: 260k → 200 OK)** |
| `claude-opus-5` | 1000000 | **1M (probed 2026-07: 677k → 200 OK, with and without the beta)** |

**haiku-4.5 is now the only 200k model on Copilot.** Everything else —
sonnet-4.6, sonnet-5, opus-4.6, opus-4.7, opus-4.8, opus-5 — is natively 1M on
the base id. (The 2026 reconciliation: opus-4.6 / opus-4.7 base ids were 200k
when this doc was first written and needed a redirect to a dedicated `-1m` /
`-1m-internal` id to reach 1M; Copilot has since **upgraded the base ids to 1M
and retired those dedicated variants**, so the redirects are gone — see
`docs/routing.md` → Retired: the opus 1M redirects. The 2026-07 pass retired
**sonnet-4.5**, which was the other 200k model — it now 400s
`model_not_supported`.) Also verified: sending the `context-1m` beta to a 200k
model returns **200** — Copilot accepts-and-ignores it (it does not 400).

## 3. Sonnet / Haiku

### Plain (no `[1m]`) — already correct

Claude Code uses 200k; for haiku-4.5 Copilot is also 200k (perfect
match); for sonnet-4.6 Copilot is actually 1M (so plain selection silently
under-uses the available window, but that's identical to the real Anthropic
API behavior and Claude Code controls the cap). The profile coerces
effort/thinking to what each model accepts. Nothing to do.

### `haiku[1m]` — graceful degradation

The user *can* land here: a user can type `haiku[1m]` explicitly and the `[1m]`
suffix forces 1M even though `modelSupports1M` is false for Haiku. For haiku-4.5
the bridge **cannot** undo the client's 1M belief and Copilot really is 200k for
that model. What happens instead:

1. Claude Code (believing 1M) lets the conversation grow past 200k.
2. Copilot returns `400 {"type":"error","error":{"type":"invalid_request_error",
   "message":"prompt is too long: N tokens > 200000 maximum"}}` — for both
   streaming and non-streaming requests (the overflow is detected before the
   stream starts, so it is an HTTP 400 with a JSON body, not an SSE event).
3. The bridge relays that body **verbatim**.
4. Claude Code's `errors.ts` matches `"prompt is too long"` →
   `prompt_too_long` → its compaction recovery (and
   `parsePromptTooLongTokenCounts` reads `N > 200000` to size the compaction).

So the bridge needs **no error-rewrite** — Copilot's error is already in the
exact shape Claude Code self-heals on. The only bridge change is hygiene: the
haiku-4.5 profile carries `StripBetas = ["context-1m-*"]` so the
bridge does not forward a 1M beta the backend cannot honor. This does **not**
change Claude Code's window belief (that is already fixed client-side); it just
keeps the outbound request honest.

> This section used to cover `sonnet-4.5[1m]` as well — the same 200k trap
> applied there. Copilot retired sonnet-4.5 in the 2026-07 reconciliation (400
> `model_not_supported`), so haiku-4.5 is the last model in this category.

### `sonnet-4.6[1m]` — natively 1M, works end-to-end

Unlike haiku-4.5, Copilot serves sonnet-4.6 with a real 1M context
window (probed 2026-06-05: an 851,612-token padded prompt returns 200 with
`copilot_usage.token_count.input = 851612`). So the bridge does **not** strip
`context-1m-*` on the sonnet-4.6 profile and does **not** do any model swap —
Claude Code's 1M belief is honored by an actually-1M backend, identity
passthrough is correct.

**Guard:** `ResponseModelRewriteStageTests.BufferedBody_UpstreamPromptTooLongError_RelayedVerbatim`
pins that the response pipeline never corrupts an error body (it has no top-level
`model` key, so the rewrite is a no-op) — protecting the self-heal from a future
refactor.

### Best results

For haiku-4.5, **don't enable 1M** — you gain nothing (Copilot is
200k there) and you trade proactive auto-compaction for reactive (one
wasted round-trip + a compaction when you hit 200k). For sonnet-4.6,
**enabling 1M is genuinely useful** — Copilot serves it. A global client-side
cap is also available if you must: `CLAUDE_CODE_AUTO_COMPACT_WINDOW=200000`
forces auto-compaction at 200k regardless of the believed window (but it is
global across all models, so it would also cap a legitimate Opus or sonnet-4.6
1M session).

## 4. Opus

`opus-4.7[1m]` and `opus-4.6[1m]` work end-to-end by **identity passthrough**.
When this doc was first written the opus-4.6 / 4.7 base ids were 200k, so the
bridge routed `<model> + context-1m` → a dedicated `-1m` / `-1m-internal`
backend and stripped the beta. The 2026 reconciliation retired those variant ids
*and* upgraded the base ids to native 1M (re-probed: a 639k / 677k-token padded
prompt returns 200 with or without `context-1m-2025-08-07`;
`ModelProfileProbe.OpusBase_LargePrompt_ProbeOneMillionContextSupport`). So there
is no model swap and no beta strip any more — the request flows straight through,
Copilot honors the 1M ctx itself, and Claude Code's 1M belief is met by the base
model.

`opus-4.8[1m]` works the same way and always has: Copilot's claude-opus-4.8 is
**natively 1M** (probed: a 260k-token padded prompt returns 200 with or without
the beta).

**Effort-derivation fix (earlier task).** For adaptive-only models (Opus 4.7
base / 4.8 / sonnet-5), `ProfileAdjuster` coerces `thinking:enabled` → `adaptive`
and *derives* `output_config.effort` from the thinking budget. That derived value
previously skipped effort validation, so Claude Code sending `thinking:enabled`
with a budget that maps to `high`/`xhigh` produced `400 output_config.effort
"high" is not supported by model …; supported values: [medium]`. Fix:
`ProfileAdjuster.Apply` re-runs `ApplyEffort` after `ApplyThinking`, so the
derived effort is validated like any client-sent one. (Since the 2026 re-probe,
Opus 4.7 base / 4.8 / sonnet-5 accept `low..max` directly, so a derived
`high`/`xhigh` is now kept as-is rather than stripped or routed to a sibling.)
See `ProfileAdjusterTests`.

## 5. Restoring 1M after `--resume` (the firstParty capability gate)

**Symptom.** On the running client (2.1.216) a bridge user starts an opus-4.8
session at 1M — either by selecting `opus[1m]` (the `[1m]` suffix trips branch ①
below on the first turn) or by installing the fix env vars from this section —
but after `--resume` with no explicit `--model` the window reverts to a 200,000
window. Claude Code's auto-compaction then fires at 200k for the rest of the
session even though Copilot's backend still serves 1M. (A plain
`claude-opus-4-8` selection with neither the `[1m]` suffix nor the env vars
starts at 200k in the first place — see the measurement table below.)

**Why (2.1.216, reverse-engineered from the shipped exe — the decompiled 2.1.159
source is stale here).** Claude Code's window function now reads a **bundled,
static model-capability table** and no longer relies on the `[1m]` suffix:

```
X4c(model, betas):                              // getContextWindowForModel
  if has1mContext(model) return 1e6             // ① literal [1m] in the string
  if betas.includes("context-1m-…") && supports_1m_beta(model) return 1e6   // ②
  if nO(model) return 1e6                        // ③ native_1m capability  ← the new one
  … return 200000

nO(model):
  cap = capabilityTable[canonical(model)].context   // static, bundled — NOT fetched
  if !cap.native_1m return false                     // opus-4-8 entry: native_1m: true
  if provider==="firstParty" && Wd() return true     // ← the gate bridge users fail
  …

Wd():                                             // "is this a real first-party host?"
  if process.env._CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL return true   // ← escape hatch
  return host(ANTHROPIC_BASE_URL) === "api.anthropic.com"
```

For a bridge user, `ANTHROPIC_BASE_URL` is `http://localhost:8765/cc`, so `Wd()`
is false → branch ③ doesn't fire → the window falls through to 200k. On the first
turn the `[1m]` suffix from `--model opus[1m]` still trips branch ①, but the
persisted transcript `message.model` is the bare `claude-opus-4-8` (CC does not
persist the `[1m]` suffix), so `--resume` re-derives 200k from branch ③ — which is
gated off. **This is why the earlier idea of injecting `[1m]` into the response
`model` does not work on 2.1.216: it's the wrong lever, and CC discards the suffix
on persist** (verified — the injection left the transcript bare and resume still
showed 200,000).

**The opt-in — two user-owned client env vars.** The escape
hatch `_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL=1` makes `Wd()` true, so branch ③
fires for a bridge base URL. An operator can put it and its companion in
`settings.json` `env`, next to `ANTHROPIC_BASE_URL`; `config claude-code`
preserves both values and leaves them absent when absent:

| env key | value | why |
| --- | --- | --- |
| `_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL` | `1` | asserts first-party so the `native_1m` capability applies to the bridge base URL |
| `DISABLE_ERROR_REPORTING` | `1` | neutralizes one side effect: asserting first-party also flips CC's error-reporting (Datadog) telemetry on; this keeps it off |

> **Second side effect — it also tightens the streaming idle bound.** Asserting
> first-party makes Claude Code apply its *first-party* stream-idle budget
> (**180 s**) instead of the 300 s it uses otherwise — measured against 2.1.220 by
> driving the real client against an upstream that goes silent on demand. Because
> Copilot sends no keepalive while a model thinks, a deep-thinking turn is
> legitimately silent for minutes, so enabling the 1M window can make a long turn
> *more* likely to be aborted by the client. The bridge does not compensate with a
> hidden timeout rewrite. Startup shows the observed global client values beside
> the exact bridge budgets; the operator chooses each native client timeout.
> Full chain and measurements:
> [`timeout-chain.md`](timeout-chain.md).

Measured end-to-end against real `claude.exe` 2.1.216 (plain `claude-opus-4-8`, no
`[1m]`):

| Moment | env set? | `contextWindow` |
| --- | --- | --- |
| first run | no | 200,000 (bug reproduced) |
| first run | **yes** | 1,000,000 |
| **`--resume` (no `--model`)** | **yes** | **1,000,000 ← the fix** |
| `--resume` (same session) | no | 200,000 (proves the env is the lever) |

No `[1m]` suffix, no bridge response rewrite; the transcript model stays
`claude-opus-4-8`, so ccusage / cost tracking are unaffected. This applies to every
native-1M model (opus-4.6/4.7/4.8, **opus-5**, sonnet-4.6, sonnet-5). For haiku-4.5
the capability table has no `native_1m`, so branch ③ never fires and it correctly
stays 200k — the env does not (and should not) change that. (sonnet-4.5 was in that
same 200k group until Copilot retired it in the 2026-07 reconciliation; its bridge
profile is gone.)

**Reading the bundled table directly.** Because the table is static and bundled,
whether a NEW model gets 1M client-side is decidable without running a turn — grep
the shipped binary for its entry rather than inferring from the family. On 2.1.220:

```
{id:"claude-opus-5", family:"opus", …
   context:{window:1e6, native_1m:!0, supports_1m_beta:!0, supports_1m_suffix:!0},
   capabilities:["effort","max_effort","xhigh_effort","adaptive_thinking",
                 "mid_conv_system","context_management","fast_mode", …],
   default_effort:"high"}
```

That single record answers three questions the bridge otherwise has to guess at:
1M applies client-side (`native_1m`), all five effort tiers are offered
(`effort` + `max_effort` + `xhigh_effort`), and mid-conversation `role:"system"` is
expected (`mid_conv_system`) — each matching what the live Copilot probes found.
Reproduce with:

```powershell
$t = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Get-Command claude).Source))
$i = $t.IndexOf('{id:"claude-opus-5"'); $t.Substring($i, 900)
```

> Caveat: the table describes what the **client** offers, not what Copilot serves.
> `claude-fable-5` also has an entry (and appears in Copilot's integrator
> allowlist) yet 400s `model_not_supported` on a live request, so it gets no bridge
> profile. Client table and server probe must agree before a model is supported.

**Side effects of asserting first-party (audited, 116 `Wd()`-gated functions +
real-client wire capture).** The env only flips `Wd()`-gated behavior (a bridge
user is already `firstParty`); inference traffic still targets the bridge base URL,
never `api.anthropic.com`; claude.ai-only paths (Teleport, Files API, subscription
features) stay closed for an API-key user. The single real side effect is the
error-reporting telemetry, which is why `DISABLE_ERROR_REPORTING=1` is written with
it. A tempting worry — that first-party would enable the tool-search beta Copilot
rejects — was disproven by wire capture: CC does not send it; the only two extra
betas on the wire (`advanced-tool-use-2025-11-20`, `cache-diagnosis-2026-04-07`)
are both accepted by Copilot. `config status` reports and drift-detects both keys.

**Wire faithfulness.** Unlike the rejected `[1m]`-injection idea, this changes no
response bytes and fabricates no model string — it is a client-side configuration
signal, so the bridge stays byte-faithful to the Anthropic API on the wire.

## 6. Re-verifying

- **Does Copilot still return the CC-recognizable overflow on 200k models?**
  Post a >200k-token body to `/cc/v1/messages` (model `claude-haiku-4.5`);
  expect `400` with `prompt is too long: N tokens > 200000
  maximum`. See `ModelProfileProbe.NonOpus_LargePrompt_Probe200kBoundary`.
- **Does sonnet-4.6 actually serve >200k?** Same probe with model
  `claude-sonnet-4.6` — expect 200 with `copilot_usage.token_count.input` well
  above 200000 (last run: 851612).
- **Does opus-4.8 actually serve >200k?** See
  `ModelProfileProbe.Opus48_LargePrompt_ProbeOneMillionContextSupport`.
- **Does Copilot accept the `context-1m` beta on the 200k models?**
  `BetaAcceptanceTests` (filter `context-1m-2025-08-07`) — expect 200
  (accept-and-ignore).
- **What window does Claude Code compute?** Drive `claude.exe --bare -p ...
  --model <m> --output-format json` at the bridge and read
  `modelUsage.<m>.contextWindow`.
- **Does the resume fix hold?** Drive a plain `claude-opus-4-8` turn through the
  bridge with `_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL=1` set, then `--resume`
  the session with no `--model`; `modelUsage.<m>.contextWindow` must read
  `1000000` on both. Drop the env and the same resume reads `200000` — the
  control proving the env is the lever. (Note: the user's own
  `~/.claude/settings.json` `env.ANTHROPIC_BASE_URL` overrides a shell env; pass a
  `--settings` file to point a test run at a non-8765 bridge.)
- **Does Claude Code fetch `/models`?** Watch the bridge log during a turn — for
  a non-`ant` user it never requests `/cc/v1/models`.
