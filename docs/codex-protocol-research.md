# Codex / Responses protocol research

> Status: research **complete** (probe + source) · 2026-06-12 · Codex `0.140.0-alpha.2`
>
> Goal: establish, with evidence, what the Codex CLI sends and what GitHub
> Copilot's `/responses` endpoint accepts — the two-track ground truth a
> follow-up change needs before any `/codex` implementation can be designed.
> This is the Codex parallel of `docs/copilot-api-research.md` (the Anthropic
> path's research doc).
>
> **Nothing here is implementation.** Findings feed the
> `research-codex-protocol` OpenSpec change's synthesis report (§4), which a
> separate implementation change consumes.

## TL;DR — verdict for the follow-up implementation change

**Codex support = near-passthrough, structurally identical to the `/cc` Claude
Code path** (parse → coerce → inject official Copilot headers → forward to native
`/responses` → stream back). **No** translation layer, **no** streaming state
machine, **no** `[DONE]` filter, **no** tool rewriting, **no** WebSocket handling.
Coercions, grounded in the full 6-model matrix (§2):

1. **`reasoning.effort` — per-model profile** (§2.2): large models (`gpt-5.3-codex`,
   `gpt-5.4-mini`, `gpt-5.4`, `gpt-5.5`) reject `minimal`; small models
   (`gpt-5-mini`, `mai-code-1-flash-internal`) reject `none` + `xhigh`. Two
   inverted profiles → a per-model effort table, NOT one global rule.
2. **strip `service_tier`** (uniform 400; §2.3)
3. **drop `tools[].type == "image_generation"`** (uniform 400; §2.4)

Everything else passes through on all 6: `function`/`apply_patch`/`web_search`
tools, `input_image` vision, encrypted-reasoning echo, summaries, the SSE stream.
Per-model edge: `mai-code-1-flash-internal` 500s on custom/`apply_patch` tools.
6 models expose `/responses`; the Codex model is **`gpt-5.3-codex`** (§2.1). Full
work-item list: §4.3. This overturns `pipeline-design.md` §3's "Codex needs
OpenAI-Chat translation" assumption (§4.4).

> **Addendum — 2026-07/08 model-set snapshot (the tables below are a 2026-06-12 snapshot).**
> The `/responses` model set and effort profiles had moved by August; the §2.1 /
> §2.2 / §4 tables reflect the original 2026-06-12 probe. The following facts
> describe the July/August state, not the current MAI contract; see the
> 2026-10-02 replacement addendum below and the live `CodexModelProfileCatalog`.
> - **Model set then:** `mai-code-1-flash-internal` was retired → **`mai-code-1-flash-picker`**;
>   the four **`gpt-5.6` codenames** (`gpt-5.6-luna` / `gpt-5.6-sol` /
>   `gpt-5.6-sol-fast` / `gpt-5.6-terra`)
>   were added. The set was no longer "6 models".
> - **Effort profiles then: THREE, not two.** The large/small split held, plus
>   a new **`xlarge`** profile for the gpt-5.6 codenames: they accept
>   `none/low/medium/high/xhigh/**max**` and reject `minimal` — the **first Codex
>   models to accept `max`** (`ResponsesProbe.Gpt56_Effort_ReProbe`). The §2.2 table's
>   effort vocabulary omits `max` precisely because no 2026-06-12 model accepted it.
>   Probe trap: the 400 body for `minimal` on these ids lists supported values
>   WITHOUT `max`, yet `max` live-probes 200 — the advertised list lies.
> - **Custom tools:** a 2026-08-28 re-probe found that
>   `mai-code-1-flash-picker` accepted the custom `apply_patch` shape (200),
>   so the old per-model custom-tool drop is retired.
> - **Multimodal function output:** a two-turn semantic sweep found that all nine
>   OpenAI profiles accepted a structured red image and answered `red`.
>   `mai-code-1-flash-picker` returned 200 but answered `blue`, so that retired
>   profile used the compatibility string fallback at the time.

> **Addendum — 2026-09-07 GPT-6 Astra.** Copilot now exposes exact
> `gpt-6-astra` on `/responses` with 1,000,000 total / 872,000 prompt / 128,000
> output tokens. Direct probes establish a fourth effort profile:
> `low/medium/high/xhigh/max` accepted; `none/minimal/ultra` rejected. Function, custom,
> web-search, and structured multimodal function output work; store/service-tier/
> image-generation keep the existing uniform rejection facts. A real Codex 0.153.3
> run requested `gpt-5.6-sol` with effort `none`, resolved to Astra/`low`, completed
> seven matching custom-exec call/output rounds, and recorded zero router/dispatch
> fatals. Replaying its 79 KB final request unchanged returned 200; changing only
> effort to `none`, `minimal`, or `ultra` returned 400. Sync and async custom tools retain the
> existing `custom_tool_call` item and SSE families.

> **Addendum — 2026-09-23 GPT-6 Luna and Sol.** Copilot exposes both exact ids on
> `/responses` at 1,000,000 total / 872,000 prompt / 128,000 output tokens. Live
> probes establish the xlarge effort contract (`none/low/medium/high/xhigh/max`
> accepted; `minimal/ultra` rejected), native function/custom/web-search tools,
> reasoning replay, prompt cache, and structured multimodal function output. A
> real Codex 0.144.1 multi-tool run loaded each reviewed supplemental resource and
> completed without router or dispatch errors.

> **Addendum — 2026-09-23 Codex model-catalog metadata and large-context confirmation.**
> `ResponsesProbe.CaptureBridgeResponsesModelCapabilities` captured the complete
> live `/models` entries for twelve of the thirteen exact
> `CodexModelProfileCatalog.KnownIds` into
> `docs/copilot-codex-model-capabilities-snapshot.json` (Enterprise account).
> `mai-code-1-flash-picker` was absent from discovery; absence alone does not
> retire its live-probed profile. The advertised limits are:

> **2026-10-02 replacement:** the exact picker id now returns 400 "not
> available for integrator `vscode-chat`". Copilot discovery lists the distinct
> `mai-code-1.1-flash` id on `/responses`; direct liveness and the full effort,
> field, tool, and structured image-output probes returned a working contract.
> The new id accepts `minimal/low/medium/high` in isolation and rejects
> `none/xhigh/max/ultra`. A real Codex request with nine tools revealed the
> cross-field rule: `minimal` plus `web_search` returns 400, while removing only
> `web_search` returns 200. The bridge preserves minimal without search and
> uses low when search is available on those two exact profiles; direct live
> probes and captured Codex requests confirm low plus `web_search` returns 200.
> The rejection and replacement-acceptance facts are per model and are not
> borrowed by a fuzzy-nearest unknown id. These are current facts; the September
> snapshot and historical picker observations below remain dated research.

> **2026-10-27 additions:** exact live and real Codex tests support
> `gpt-5.4-nano`, `gpt-6.1-terra`, and `mai-code-2-flash`. Their accepted effort
> sets are respectively `none/low/medium/high/xhigh`,
> `none/low/medium/high/xhigh/max`, and
> `minimal/none/low/medium/high/xhigh/max`; rejected values fall back to `low`.
> All three accept function/custom/web-search tools, prompt-cache and reasoning
> fields, and a two-turn structured image function result. The ordinary
> `store:true`, `service_tier`, and `image_generation` rejections remain.
> MAI 2 rejects `minimal + web_search` but accepts low with that tool and minimal
> without it. Real exact-model streaming requests reconfirmed all rewrite axes,
> including Nano's standalone minimal rejection after removing search as a
> validation-order confounder. Each model completed three actual client tool
> round-trips with no router fatals, ERROR rows, or retries. Terra additionally
> appeared visibly in real Codex `model/list` with precisely
> low/medium/high/xhigh/max, backed by a pinned complete official resource.
> Nano/MAI 2 have no complete official Codex resource and stay explicit-id only.
> `gpt-5.6-luna-utility` returned integrator-unavailable 400. Native Codex → GPT
> requires full client compatibility. Cross-family Codex → Grok requires faithful
> passthrough, including upstream errors; rejecting a forwarded Codex-specific
> field does not imply a bridge compatibility defect. Grok coding-agent
> compatibility is not currently planned. No Claude calls were made here.
>
> | models | total context | max prompt | max output |
> | --- | ---: | ---: | ---: |
> | `gpt-5.4`, `gpt-5.5`, `gpt-5.6-{luna,sol,sol-fast,terra}` | 1,050,000 | 922,000 | 128,000 |
> | `gpt-6-luna`, `gpt-6-sol` | 1,000,000 | 872,000 | 128,000 |
> | `gpt-6.1-sol` (2026-10-02 live discovery, not in this September snapshot) | 1,050,000 | 922,000 | 128,000 |
> | `gpt-6-astra` | 1,050,000 | 1,050,000 | 128,000 |
> | `gpt-5.3-codex`, `gpt-5.4-mini` | 400,000 | 272,000 | 128,000 |
> | `gpt-5-mini` | 264,000 | 128,000 | 64,000 |
>
> Astra's prompt and output maxima share the same total window. The bridge
> validates each one against that total. To check actual request acceptance,
> the nine 1M-class models were independently re-probed by
> `ResponsesProbe.OneMillionClass_RealCodexBytes_AcceptBeyondFormer272kCeiling`.
> The probe replayed a real Codex 0.144.x `Kind=ClientBehavior` upstream request
> (complete instructions, tools, metadata, streaming and headers), changing only
> the exact model id and appending a padding input. On 2026-08-05 the original
> five returned HTTP 200 and reported input usage around 308k; on 2026-08-28 an
> exact `gpt-5.6-sol-fast` capture returned 200 with 310,465 input tokens, and on
> 2026-09-23 Luna and Sol each accepted a 310,101-token real request. This
> establishes acceptance beyond 272k. On 2026-12-15
> `Astra63_RealCodexBytes_AcceptBeyondSharedWindowCompactionThreshold`
> replayed GPT-6.3 Astra tool history with additional user text. Copilot
> reported 901,691 input tokens, above the 892,000 compaction threshold.
> The exact admission ceiling remains untested.

> **Addendum — 2026-08-05 exact-version official catalog source.** Codex sends
> a three-part `client_version` query value; prerelease builds retain their
> complete identity in the leading Codex User-Agent product instead. The
> matching official catalog is available at
> `https://raw.githubusercontent.com/openai/codex/rust-v{complete-version}/codex-rs/models-manager/models.json`.
> Live probes for `rust-v0.144.1` and `rust-v0.147.0-alpha.1.2` returned 200.
> Raw GitHub serves the JSON as `text/plain` with a weak ETag; replaying that
> ETag in `If-None-Match` returned 304. Therefore the bridge validates JSON from
> exact bytes rather than trusting MIME, preserves the full version in the tag,
> and uses ETag only as an upstream revalidation token. It never falls back to a
> stable, adjacent, latest, branch, or embedded catalog.
>
> A real `0.147.0-alpha.1.2` capture corrected the identity detail: Codex's
> `client_version_to_whole()` intentionally sends `client_version=0.147.0`, while
> desktop requests carry `User-Agent: Codex Desktop/0.147.0-alpha.1.2 (...)`,
> while real `codex exec` carries `User-Agent: codex_exec/0.147.0-alpha.1.2 (...)`.
> The bridge therefore extracts a complete recognized Codex user-agent version
> only when its three-part core matches the query; explicit complete queries must
> match it exactly. Contradictory identity fails before I/O. No tag enumeration is
> used to guess which alpha produced a three-part query.



## 0. Provenance (stamp every finding against this)

| Artifact | Version / ref | Location |
| --- | --- | --- |
| Local Codex CLI (Track-B capture target) | `codex-cli 0.140.0-alpha.2` | `C:\Users\yahu2\AppData\Local\OpenAI\Codex\bin\f1c7ee7a13db5fed\codex.exe` (not on PATH) |
| Codex source (Track-B source read) | git `bf667c7` (2026-06-12), reports `0.0.0-dev` (release version injected at build) | `references/codex/` (shallow clone, read-only) |
| OpenAI SDK (Responses type source) | `openai@6.42.0` | `references/openai-sdk-pkg/package/resources/responses/` |
| Copilot account (Track-A probe target) | Enterprise (`api.enterprise.githubcopilot.com`) | live |

> ⚠ The source clone (`main`, `bf667c7`) may be slightly ahead of the local
> `0.140.0-alpha.2` exe. Where source and captured bytes disagree, the
> **capture** is authoritative for what *this* exe sends; note the delta.

## 1. Entry facts (verified before probing)

### 1.1 Codex CLI speaks the Responses API only
- `wire_api` accepts a single value, `responses`; Chat Completions (`wire_api="chat"`) was removed Feb 2026. Custom provider via `[model_providers.<id>]` with `base_url`, `env_key` (→ `Authorization: Bearer`), `http_headers`, `query_params`. Effort vocabulary: `minimal | low | medium | high | xhigh`.
- Source: `developers.openai.com/codex/config-reference` (fetched 2026-06-12).

### 1.2 Copilot exposes a native `/responses` endpoint
- Official `@vscode/copilot-api`: `DomainService.capiResponsesURL` → `${capiBaseURL}/responses`. Cite: `references/vscode-copilot-api-pkg/package/dist/index.js` (`DomainService` getters, ~offset 2300; see `docs/copilot-api-research.md` §3.0.1).
- So Codex(Responses) → Copilot(`/responses`) is structurally parallel to Claude Code(Anthropic) → `/v1/messages`.

### 1.3 Codex calls TWO response paths (source finding, to confirm by capture)
- `references/codex/codex-rs/core/src/client.rs:150-151`:
  `const RESPONSES_ENDPOINT: &str = "/responses";`
  `const RESPONSES_COMPACT_ENDPOINT: &str = "/responses/compact";`
- The `/responses/compact` path was **not** in the prior reference reading (`copilot-api-anthropic` only handles `/responses`). Whether Copilot implements `/responses/compact` is an open question for Track A.

### 1.4 Behavior reference (not type source)
- `references/copilot-api-anthropic/src/routes/responses/handler.ts` + `services/copilot/create-responses.ts`: near-passthrough (parse `ResponsesPayload` → drop `image_generation`, rewrite `apply_patch` custom→function, optional `web_search` strip → forward → stream SSE, drop `[DONE]`). Hand-rolls its Responses types — **not** a reliable type oracle; the official SDK (§0) is.

### 1.5 Lower-quality reference
- `references/agent-maestro/docs/openai-responses-api-design.md` — reference only; its Anthropic work is far worse than this project's. Not load-bearing.

## 2. Track A — Copilot `/responses` backend wire-truth

> Populated by `tests/CopilotBridge.Playground/ResponsesProbe.cs`. Each
> subsection records raw status lines / request ids / event lists.

### 2.1 Models advertising `/responses`
Probed live via `ResponsesProbe.DiscoverResponsesModels` (2026-06-12, Enterprise).
**6 models carry `/responses`** in `supported_endpoints`:

| Model | endpoints | max ctx | max out | `reasoning_effort` (advertised) | vision |
| --- | --- | --- | --- | --- | --- |
| `gpt-5.3-codex` | `/responses`, `ws:/responses` | 400k | 128k | `low, medium, high, xhigh` | yes |
| `gpt-5.4-mini` | `/responses`, `ws:/responses` | 400k | 128k | `none, low, medium, high, xhigh` | yes |
| `gpt-5.4` | `/responses`, `ws:/responses`, `/chat/completions` | 1.05M | 128k | `none, low, medium, high, xhigh` | yes |
| `gpt-5.5` | `/responses`, `ws:/responses` | 1.05M | 128k | `none, low, medium, high, xhigh` | yes |
| `mai-code-1-flash-internal` | `/responses` only | 256k | 128k | `none, low, medium, high, xhigh` | no |
| `gpt-5-mini` | `/responses`, `ws:/responses` | 264k | 64k | `low, medium, high` | yes |

Findings:
- **The Codex model on this account is `gpt-5.3-codex`** (not `gpt-5-codex`/`gpt-5-codex`-style ids from docs). This is the id a Codex CLI default would most plausibly target.
- A **`ws:/responses`** endpoint variant is advertised alongside `/responses` (the WebSocket transport, §3.1). HTTP `/responses` is present on all 6, so the bridge's HTTP path is universally available.
- `gpt-5.4` additionally exposes `/chat/completions` (legacy); irrelevant since Codex is Responses-only.
- `mai-code-1-flash-internal` is `/responses`-only (no `ws:`, no vision) — an internal model.
- Advertised `reasoning_effort` arrays differ per model and **do not match actual acceptance** — see the live matrix in §2.2 (e.g. `gpt-5.3-codex` advertises no `none` but accepts it; the small models advertise only `[low,medium,high]` but accept `minimal`). Treat `/models` capability arrays as a hint, never as truth.
- Raw dump: `docs/scratch/responses-models-dump.txt`.

### 2.2 `reasoning.effort` acceptance per model
Probed `ResponsesProbe.Effort_ProbeAcceptance` (2026-06-12) across **all 6
models** × 7 effort values. **Effort acceptance is per-model — two inverted
profiles** (this is NOT uniform; an earlier 2-model probe wrongly concluded
"only minimal rejected"):

| effort | gpt-5.3-codex | gpt-5.4-mini | gpt-5.4 | gpt-5.5 | gpt-5-mini | mai-code-1-flash |
| --- | --- | --- | --- | --- | --- | --- |
| _absent_ | 200 | 200 | 200 | 200 | 200 | 200 |
| `minimal` | **400** | **400** | **400** | **400** | **200** | **200** |
| `none` | 200 | 200 | 200 | 200 | **400** | **400** |
| `low` | 200 | 200 | 200 | 200 | 200 | 200 |
| `medium` | 200 | 200 | 200 | 200 | 200 | 200 |
| `high` | 200 | 200 | 200 | 200 | 200 | 200 |
| `xhigh` | 200 | 200 | 200 | 200 | **400** | **400** |

**Two effort profiles:**
- **"large"** (`gpt-5.3-codex`, `gpt-5.4-mini`, `gpt-5.4`, `gpt-5.5`): accept `none, low, medium, high, xhigh`; reject `minimal`.
- **"small"** (`gpt-5-mini`, `mai-code-1-flash-internal`): accept `minimal, low, medium, high`; reject `none` AND `xhigh` — **the inverse of the large set at the boundaries**.

- `minimal` 400 body: `{"error":{"message":"Unsupported value: 'minimal' is not supported with the 'gpt-5.5' model. Supported values are: 'none', 'low', 'medium', 'high', and 'xhigh'.","code":"invalid_request_body"}}`.
- **Advertised ≠ actual** (again): `gpt-5.3-codex` advertises no `none` yet accepts it; both small models advertise only `[low,medium,high]` yet accept `minimal`. → The bridge MUST use a **per-model effort profile** (the `ModelProfileCatalog` lesson), not one global effort rule.

### 2.2b reasoning-effort: per-model coercion the bridge needs
- A request with `minimal` to a **large** model → drop or map to `low`.
- A request with `none`/`xhigh` to a **small** model → drop (`none`) or clamp `xhigh`→`high`.
- low/medium/high + absent are universally safe.

### 2.3 Responses-specific field acceptance
Probed `ResponsesProbe.Field_ProbeAcceptance` (2026-06-12) across **all 6
models**, each field in isolation. **Uniform across all models** (gateway-level,
not per-model):

| field | result (all 6) | note |
| --- | --- | --- |
| `reasoning.summary:"auto"` | **200** | accepted |
| `include:["reasoning.encrypted_content"]` | **200** | **accepted — Codex multi-turn reasoning works** (Codex sends this whenever reasoning is on, §3.2) |
| `prompt_cache_key` | **200** | accepted (Codex always sends it) |
| `store:true` | **400** | `{"message":"store is not supported","code":"unsupported_value","param":"store",...}` — Codex sends `store=false` for non-Azure anyway (§3.2), harmless |
| `service_tier` | **400** | `{"message":"service_tier is not supported","param":"service_tier",...}` — **must strip** (same as Anthropic path stripped service_tier) |

### 2.4 Tool acceptance
Probed `ResponsesProbe.Tool_ProbeAcceptance` (2026-06-12) across **all 6 models**,
Responses-native tool shapes (top-level name + `type` discriminant):

| tool `type` | result | note |
| --- | --- | --- |
| `function` | **200** all 6 | accepted as-is (Responses-native shape) |
| `custom` (`apply_patch`) | **200** on 5; **500** on `mai-code-1-flash-internal` | **accepted as-is — NO rewrite needed** (contradicts `copilot-api-anthropic` which rewrites custom→function). The flash model 500s on custom/grammar tools — a per-model gap to note. |
| `web_search` | **200** all 6 | accepted — differs from `/v1/messages` (which 400s Anthropic web search) |
| `image_generation` | **400** all 6 | `{"message":"The requested tool image_generation is not supported.","param":"tools",...}` — **must drop** |

### 2.6 Vision (`input_image`)
Probed `ResponsesProbe.Vision_ProbeAcceptance` (2026-06-12), 100×100 PNG as a
`data:image/png;base64,…` URL in an `input_image` content part (Responses shape,
not Anthropic's `image`/`source`):

| model | result |
| --- | --- |
| gpt-5.3-codex, gpt-5.4-mini, gpt-5.4, gpt-5.5, gpt-5-mini | **200** |
| mai-code-1-flash-internal | not vision-capable (skipped) |

`input_image` passes through unchanged on all vision-capable models. The bridge
should still set `Copilot-Vision-Request: true` when an `input_image` is present
(mirrors the Anthropic path's vision header).

### 2.5 Streaming event sequence
Probed `ResponsesProbe.Streaming_CaptureEventSequence` (2026-06-12,
`gpt-5.3-codex`, `stream:true`, **with a forced tool call**). Ordered events:

```
text turn:                         tool-call turn (forced):
response.created                   response.created
response.in_progress               response.in_progress
response.output_item.added         response.output_item.added       (message)
response.content_part.added        response.output_item.done
response.output_text.delta (×N)    response.output_item.added       (function_call)
response.output_text.done          response.function_call_arguments.delta
response.content_part.done         response.function_call_arguments.done
response.output_item.done          response.output_item.done
response.completed                 response.completed
```

- Tool calls stream as **`response.function_call_arguments.delta` / `.done`**
  (the events Codex's parser consumes for the tool loop, §3.3) — confirmed live,
  not just text deltas.
- **NO `[DONE]` terminator** on either turn — `/responses` ends cleanly at
  `response.completed`, unlike Copilot's `/v1/messages` (which appends `[DONE]`).
  So the bridge does **not** need a DONE-filter on this path.
- Terminal `response.completed` is exactly what Codex's SSE parser requires
  (§3.3) → clean event-stream passthrough is viable.
- Non-stream responses also carry the `copilot_usage` extension (same as the
  Anthropic path); Codex tolerates unknown fields (§3.3).
### 2.3 Responses-specific field acceptance _(pending — Task 2.5)_
### 2.4 Tool acceptance _(pending — Task 2.6)_
### 2.5 Streaming event sequence _(pending — Task 2.7)_

## 3. Track B — what Codex CLI actually sends

> Source read from `references/codex/` (§0 ref), confirmed against captured
> bytes from the local exe (§0).

### 3.1 API surface (sub-paths)
Source (`references/codex/codex-rs/core/src/client.rs`, git `bf667c7`):
- `RESPONSES_ENDPOINT = "/responses"` (`:150`) — the main turn path.
- `RESPONSES_COMPACT_ENDPOINT = "/responses/compact"` (`:151`) — unary compaction; **not** in the `copilot-api-anthropic` reference. Copilot support unknown (Track-A open Q).
- `MEMORIES_SUMMARIZE_ENDPOINT = "/memories/trace_summarize"` (`:155`) — memory feature; almost certainly not on Copilot.

> ⚠ Codex also has a **Responses-over-WebSocket v2** transport (`response.create`,
> beta `responses_websockets=2026-02-06`, `client.rs` WS machinery). **Gated off
> for custom providers**: `ModelProviderInfo.supports_websockets` defaults to
> `false` (`model-provider-info/src/lib.rs:135-136`), and
> `responses_websocket_enabled()` returns false unless it's set
> (`client.rs:765-773`). So a bridge provider that does NOT set
> `supports_websockets=true` → `stream()` takes the HTTP branch
> `stream_responses_api` (`client.rs:1556-1607`). **The bridge sees plain HTTP
> `POST /responses` SSE.** Confirm by capture (Task 3.4).

### 3.2 Request body shape
`ResponsesApiRequest` (`codex-api/src/common.rs:182-203`), built by
`build_responses_request` (`core/src/client.rs:706-760`). Fields on the wire:

| Field | Source value | Bridge note |
| --- | --- | --- |
| `model` | `model_info.slug` (`:744`) | exact id form Codex sends — reconcile with Copilot ids (Track-A) |
| `instructions` | `prompt.base_instructions.text` (`:716`); omitted if empty | top-level system prompt (not in `input`) |
| `input` | `Vec<ResponseItem>` (`:717`) | conversation items; image `detail` stripped under responses-lite |
| `tools` | `create_tools_json_for_responses_api` (`:718`) | shape TBD (Task 3.x) |
| `tool_choice` | hardcoded `"auto"` (`:748`) | |
| `parallel_tool_calls` | `prompt.parallel_tool_calls && !use_responses_lite` (`:749`) | |
| `reasoning` | `build_reasoning(model_info, effort, summary)` (`:719`) | model-gated; shape TBD |
| `store` | `provider.is_azure_responses_endpoint()` (`:751`) | **`false` for Copilot/bridge** (non-Azure) — no server persistence |
| `stream` | hardcoded `true` (`:752`) | Codex always streams |
| `include` | `["reasoning.encrypted_content"]` iff `reasoning.is_some()` else `[]` (`:720-724`) | **Codex expects encrypted reasoning echoed back** — Track-A must-probe |
| `service_tier` | `model_info.service_tier_for_request(...)` (`:742`); omit if None | Anthropic path showed Copilot strips `service_tier` — likely reject/ignore |
| `prompt_cache_key` | always `Some(self.prompt_cache_key())` (`:741,755`) | |
| `text` | verbosity + output_schema (`:736`); omit if None | `output_schema` → `text.format` JSON-schema |
| `client_metadata` | `responses_metadata.client_metadata()` (`:757`) | Codex-internal metadata map |

Codex-specific request **headers** (`build_responses_headers`, `client.rs:1649-1667`,
+ consts `:133-149`): `x-codex-beta-features`, `x-codex-turn-state`,
`x-codex-turn-metadata`, `x-codex-installation-id`, `OpenAI-Beta`, etc. Whether
Copilot tolerates/ignores these is a Track-A/■capture question.

### 3.3 Streaming expectations
HTTP SSE parser: `process_sse` + `process_responses_event`
(`codex-api/src/sse/responses.rs:276-410, 412+`). Events Codex consumes:

| SSE `type` | Codex action |
| --- | --- |
| `response.created` | start |
| `response.output_item.added` / `.done` | item lifecycle (message, function_call, reasoning, …) |
| `response.output_text.delta` | assistant text delta |
| `response.custom_tool_call_input.delta` | tool-call argument delta (by `item_id`/`call_id`) |
| `response.reasoning_text.delta` | reasoning content delta (`content_index`) |
| `response.reasoning_summary_text.delta` / `response.reasoning_summary_part.added` | reasoning summary |
| `response.completed` | terminal — carries `id`, `usage`, `end_turn` |
| `response.failed` | terminal error — message pattern-matched into context-window / quota / invalid-prompt / overloaded / retryable |
| `response.incomplete` | terminal — `incomplete_details.reason` |

Parser robustness (matters for the bridge):
- **Unknown event types are ignored** (`_ => trace!("unhandled responses event")`, `:404-405`) — extension fields/events won't break Codex.
- **Unparseable `data:` lines are skipped** (`continue`, `:452-457`).
- **A terminal event is REQUIRED**: if the stream closes with no `response.completed`/`failed`/`incomplete`, Codex errors `"stream closed before response.completed"` (`:435-441`). The bridge must forward the terminal event.
- **No `[DONE]` handling** — Codex keys off `response.completed`, so a trailing OpenAI-style `[DONE]` would just be an "unhandled event" (harmless), unlike the Anthropic SDK which choked on it (Anthropic path §8.6). Filtering it is optional, not required, for Codex. _(Confirm Copilot even emits it on `/responses` — Track-A 2.5.)_

Request-side reasoning/text structs (`codex-api/src/common.rs:124-161`):
- `Reasoning { effort?, summary?, context? }` — all omitted-if-None; `effort` ∈ `ReasoningEffortConfig`.
- `TextControls { verbosity?, format? }`; `format` = JSON-schema (`output_schema`).
- `reasoning` only emitted when `model_info.supports_reasoning_summaries` (`client.rs:686`); else the whole field is `None`.

### 3.4 Source-vs-capture deltas
**Live capture done** (2026-06-12). Drove the real `codex.exe`
(`0.140.0-alpha.2`) via `codex exec --json` at a throwaway HTTP capture server
(`docs/scratch/codex-capture-server.ps1`), custom provider injected with `-c`
(`base_url=http://127.0.0.1:18799/codex`, `wire_api=responses`, `env_key=CAPI_KEY`)
— `~/.codex/config.toml` untouched. 6 real `POST /codex/responses` captured
(retries appending turn history). Source read **confirmed**; deltas/additions:

**Confirmed exactly (source == wire):**
- Path `POST {base_url}/responses` (= `/codex/responses`), per `url_for_path` (§3.1).
- Auth `Authorization: Bearer dummy-key-123` (env_key → Bearer).
- `Accept: text/event-stream`, `Content-Type: application/json`, **HTTP not WebSocket** (custom provider, `supports_websockets` unset — §3.1 confirmed live).
- Body fields = the 13 `ResponsesApiRequest` fields (§3.2): `model`, `instructions`, `input`, `tools`, `tool_choice:"auto"`, `parallel_tool_calls:true`, `reasoning`, `store:false`, `stream:true`, `include`, `prompt_cache_key`, `text`, `client_metadata`.
- `store:false` ✅, **`service_tier` NOT sent** ✅ (absent in all 6 captures), `include` **is an array** `["reasoning.encrypted_content"]` ✅ (matches `Vec<String>` source — an earlier guess that it might be scalar was wrong).

**New facts only the capture gave:**
- **Default `reasoning.effort = "medium"`**, `text.verbosity = "low"` for `gpt-5.3-codex` (CLI default, no flags).
- **Codex's default toolset = 14 tools**, types: `function` (×10, incl. `shell_command`, `apply_patch` sibling utilities, `update_plan`), `custom` (`apply_patch`), `namespace` (`mcp__node_repl`), `tool_search`, **`web_search`**. Both tool types are accepted in ordinary Codex requests. On the minimal-capable `gpt-5-mini` and `mai-code-1.1-flash` profiles, Copilot rejects `minimal` when `web_search` is present; T2 keeps the tool and sends `low` for that combination. **`image_generation` is NOT in the default set** → the "drop image_generation" coercion (§4.2) is defensive, rarely exercised.
- First input item is **`role:"developer"`** (not `system`) — Codex uses the developer role for its preamble; `instructions` (~12KB) carries the system prompt separately.
- Codex-specific **headers on the wire**: `x-codex-beta-features`, `x-codex-turn-metadata` (rich JSON: session/thread/turn ids, workspace git origin + commit + dirty flag), `x-codex-window-id`, `session-id`, `thread-id`, `x-client-request-id`, `originator: codex_exec`, `User-Agent: codex_exec/0.140.0-alpha.2 (...) WindowsTerminal`. The bridge will **replace** these with the official VS Code Copilot header set (as `/cc` does) — Copilot won't recognize `x-codex-*`.

**Caveat:** the capture server returned a minimal stub SSE; codex retried 6× and
exited non-zero (the stub didn't fully satisfy its turn loop). That does **not**
affect request-shape capture (the requests are what Track B needs) — but a true
end-to-end success belongs to the follow-up change's headless harness against the
real bridge. Captured under git `bf667c7` source / `0.140.0-alpha.2` exe.

### 3.4.1 Codex Desktop 0.147 / gpt-5.6 request-fidelity audit (2026-08-07)

A 233-turn production corpus plus a fresh B3 real-client run exposed newer
Responses Lite fields and resolved their Copilot acceptance with paired captured-
body probes:

- every request carries `reasoning.context:"all_turns"`; Codex source sets it
  only for Responses Lite and documents omission as the `current_turn` default;
  restoring it on the real body returned 200, and an isolated explicit
  `context:null` request also returned 200;
- input messages carry `id` and assistant `phase`; valid `msg*` ids, phase, and
  `function_call_output.id` returned 200 when restored together;
- an older assistant or developer `id:"item_0"` is invalid on Copilot `/responses` and returns
  400 (`Expected an ID that begins with 'msg'`), so only that field requires a
  narrow destination correction;
- developer messages are accepted in-place; a complete current request containing
  developer items, reasoning context, namespaced function history, custom exec
  history and reasoning replay returned 200 without T1/T2 normalization;
- a real native `function_call_output.output` array containing ordered
  `input_text` blocks returned 200 when restored as the only changed axis, so
  native arrays must not be flattened;
- the same B3 run completed namespaced `collaboration.list_agents` and custom
  `exec` call/output loops with zero Codex router/error rows.

These are destination wire facts, not a license for source↔destination coupling:
the Responses source pushes provider data and positions into IR extensions; the
Responses destination pulls them and applies the invalid-id rule independently.

### 3.4.2 Codex 0.153.3 standalone named function outputs (2026-09-06)

Codex commit `763787d061` / PR #39782 (“Support standalone named function call
outputs”), present in `rust-v0.153.3`, deliberately widened the internal
`ResponseItem::FunctionCallOutput` shape:

- a paired output has `call_id` and corresponds to a preceding model tool call;
- a standalone external-tool event omits `call_id`, requires a non-empty `name`,
  may carry `namespace`, and is injected through app-server `thread/inject_items`;
- the app-server contract says the standalone shape retains **tool-tier authority**
  and must be persisted and included in subsequent model requests.

This is not a serialization loss. A real Desktop 0.153.3 rollout created the item
as `{type:"function_call_output",name:"automation_update",namespace:"codex_app",
output:"<heartbeat>..."}` before HTTP serialization. The matching 999,702-byte
capture contained 103 such persisted heartbeat items and no `call_id`; bridge 0.5.14
rejected the first one at source-generated deserialization because its DTO still
declared `call_id` required.

The 2026-09-06 `ResponsesProbe.StandaloneNamedFunctionOutput_AcceptanceMatrix`
found seven accepting models and three rejections (`gpt-5.6-sol`, `gpt-5-mini`,
and the now-retired `mai-code-1-flash-picker`). The 2026-10-02 recheck of the
same minimal item returned 200 on `gpt-5.6-sol` and `gpt-5-mini`; the live
replacement `mai-code-1.1-flash` also returned 200. All current ids in that
probe matrix now accept the standalone named output without `call_id`.

Adding an arbitrary compatibility id remains invalid when no matching tool
call exists: the synthetic-id probes return `No tool call found for function
call output with call_id ...`. A sanitized Desktop heartbeat body with two
persisted standalone events returned 200 on `gpt-5.6-sol-fast`. The bridge
preserves the native item and requested model rather than fabricating history.

### 3.5 Tool shapes Codex emits
`ToolSpec` enum, serialized `#[serde(tag="type")]` (`tools/src/tool_spec.rs:15-64`).
`create_tools_json_for_responses_api` just `serde_json::to_value`s each (`:78-89`).
Tool `type` discriminants on the wire:

| `type` | Variant | Note |
| --- | --- | --- |
| `function` | `Function(ResponsesApiTool)` | standard function tool — `{type:"function", name, description, parameters, strict}` (top-level name, Responses shape) |
| `namespace` | `Namespace` | grouped tools |
| `tool_search` | `ToolSearch{execution,description,parameters}` | server-side tool search |
| `image_generation` | `ImageGeneration{output_format}` | `copilot-api-anthropic` **drops** this for Copilot |
| `web_search` | `WebSearch{…}` | even OpenAI's own code has a TODO: "we get an error on web_search although the API docs say it's supported" (`:30-32`). Anthropic path: Copilot rejects web search. Track-A must-probe. |
| `custom` | `Freeform(FreeformTool)` | freeform/grammar tools incl. **`apply_patch`** — `{type:"custom", name, description, format:{type,syntax,definition}}`; `copilot-api-anthropic` **rewrites** `apply_patch` custom→function |

Track-A must establish which of these Copilot's `/responses` accepts vs rejects vs needs-rewritten (Task 2.6). Codex sends Responses-native function shape (top-level `name`/`parameters`), **not** the Chat `{type:function, function:{…}}` wrapper.

## 4. Synthesis — A ∩ B

### 4.1 Intersection table
What Codex sends (Track B) × what Copilot `/responses` accepts (Track A) → bridge action:

| Element | Codex sends (B) | Copilot accepts (A) | Bridge action |
| --- | --- | --- | --- |
| transport | HTTP `POST /responses` SSE (WS opt-in only, off for custom provider, §3.1) | HTTP `/responses` on all 6 models (§2.1) | **passthrough** — no WS to worry about |
| `model` | `model_info.slug` (§3.2); live: `gpt-5.3-codex` (§3.4) | `gpt-5.3-codex`, `gpt-5.4*`, `gpt-5.5`, `gpt-5-mini`, `mai-code-1-flash-internal` (§2.1) | map/validate slug → known model (profile catalog) |
| `input[].role` | `developer` for preamble + `user`/`assistant` (§3.4) | accepted (live capture turns 200 in probe shape) | passthrough |
| `reasoning.effort` | from `none/low/medium/high/xhigh` config (§3.2); `minimal` possible | **per-model** (§2.2): large models reject `minimal`; small models reject `none`+`xhigh` | **per-model coercion** (profile catalog) — not one global rule |
| `reasoning.summary` | sent when reasoning on (§3.2) | 200 (§2.3) | passthrough |
| `reasoning.context` | `all_turns` for Responses Lite (0.147) | 200 on real gpt-5.6 body (§3.4.1) | passthrough; omission changes semantics to `current_turn` |
| `include:["reasoning.encrypted_content"]` | sent whenever reasoning on (§3.2) | 200 (§2.3) | **passthrough — multi-turn reasoning works** |
| `store` | `false` for non-Azure (§3.2) | `true`→400, but Codex sends `false` | passthrough (Codex's value is fine); strip only if ever `true` |
| `service_tier` | model-gated (§3.2) | **400** (§2.3) | **strip** |
| `prompt_cache_key` | always (§3.2) | 200 (§2.3) | passthrough |
| `tools: function` | Responses-native shape (§3.5) | 200 (§2.4) | passthrough |
| `tools: custom`/`apply_patch` | freeform (§3.5) | Historical `-internal` flash returned 500 (§2.4); current `mai-code-1.1-flash` accepts it (200) | passthrough; the per-profile drop remains available for a future rejecting model |
| `tools: web_search` | (§3.5) | 200 in the original isolated tool probes (§2.4); `gpt-5-mini` and `mai-code-1.1-flash` return 400 for `minimal` plus `web_search` and 200 for `low` plus `web_search` (2026-10-02) | retain the tool; coerce `minimal` to the probed compatible `low` only when the exact profile records both facts; never borrow the rule for an unknown id |
| `tools: image_generation` | (§3.5) | **400** all 6 (§2.4) | **drop** |
| vision `input_image` | data-URL image part | 200 on 5 vision models (§2.6) | passthrough; set `Copilot-Vision-Request: true` |
| `tool_choice` | `"auto"` (§3.2) | 200 | passthrough |
| message `id` / `phase` | valid `msg*` ids plus commentary/final phase; older message history may use `item_0` | valid metadata 200; assistant and developer `item_0` id 400 (§3.4.1) | preserve valid metadata; omit only rejected id on every message path and report coercion |
| `function_call_output.output` array | ordered native content items (0.147 desktop) | real captured array 200 (§3.4.1) | passthrough unchanged; never use Claude flattening |
| standalone named `function_call_output` | 0.153.3 external tool event: no `call_id`, non-empty `name`, optional `namespace` (§3.4.2) | All current ids in the 2026-10-02 probe matrix accept; the retired MAI picker and two GPT ids rejected in September (§3.4.2) | preserve item, authority, model, and order; never invent an id/call/message/route |
| `stream` | always `true` (§3.2) | streams cleanly (§2.5) | passthrough |
| SSE response | parser tolerant, needs terminal `response.completed`, no `[DONE]` handling (§3.3) | ends at `response.completed`, **no `[DONE]`** (§2.5) | **passthrough — no DONE-filter needed** |
| headers `x-codex-*` | sent (§3.2) | not probed for rejection; Copilot generally ignores unknowns | passthrough; bridge adds its own official Copilot headers (replace, like `/cc`) |

### 4.2 Implementation-shape recommendation
**Codex support is a near-passthrough — structurally identical to the Claude Code
`/cc` path** (parse → coerce → inject official Copilot headers → forward to native
`/responses` → stream back). The hub-IR/translation machinery is NOT needed.
Coercions, all evidence-grounded:

1. **`reasoning.effort` — per-model profile** (§2.2), NOT one global rule:
   - large (`gpt-5.3-codex`, `gpt-5.4-mini`, `gpt-5.4`, `gpt-5.5`): reject `minimal` → map to `low`/drop.
   - small (`gpt-5-mini`, `mai-code-1-flash-internal`): reject `none` (drop) and `xhigh` (clamp `high`).
   This is the single biggest correction from full-matrix coverage — a 2-model probe wrongly read it as "drop minimal globally."
2. **strip `service_tier`** (§2.3; uniform 400 across all 6).
3. **drop `tools[].type == "image_generation"`** (§2.4; uniform 400 across all 6).

Everything else is byte-passthrough across all 6 models: `function`/`apply_patch`/`web_search`
tools, `input_image` vision (§2.6), `include:reasoning.encrypted_content`, `reasoning.summary`,
`prompt_cache_key`, `store:false`, the full SSE stream (incl. `function_call_arguments.*`).
**No `[DONE]` filter** (§2.5) and **no tool rewriting** (§2.4) — both of which the
`copilot-api-anthropic` reference does; probes show neither is necessary here.

**Per-model edge:** `mai-code-1-flash-internal` returns **500** on custom/`apply_patch`
tools (§2.4) — a server-side fault the bridge can't fix; the profile should flag it
as not-custom-tool-capable.

This is the verdict the loop produced — "passthrough + a per-model effort profile +
2 uniform strips," grounded in the full 6-model matrix, not extrapolated.

### 4.3 Follow-up implementation change — work items (sized to findings)
A separate change implements (each tied to a finding):

- **`/codex/v1/responses` endpoint** under `Endpoints/Codex/`, per-client prefix (parallels `/cc`). Sub-route only `/responses` for now; `/responses/compact` + `/memories/*` (§3.1) are **out of scope** unless a later capture shows Codex hits them against a custom provider (likely not — they're OpenAI-backend features).
- **DTOs** `Models/Responses/` from `references/openai-sdk-pkg/` (§0), registered in `Models/JsonContext.cs` (AOT). Minimal set: the `ResponsesApiRequest` fields (§3.2) + the SSE event types (§2.5/§3.3).
- **Per-model effort profile catalog** (the real work — §4.2 item 1): model-keyed effort sets, the uniform strips (`service_tier`, `image_generation`), and a dormant per-profile custom-tool rejection flag. The retired internal flash id once needed that flag; live `mai-code-1.1-flash` accepts custom tools. The catalog remains simpler than the Anthropic `ProfileAdjuster` (no thinking-shape coercion or mid-conv-system fold).
- **Header build**: reuse the existing endpoint-agnostic `CopilotHeaderFactory` (no `/responses`-specific header beyond the official set; confirmed §1.4 + reuse in probe). Set `Copilot-Vision-Request:true` when `input_image` present (§2.6); set `x-initiator` per last input item (reference `responses/utils.ts`).
- **Streaming**: plain SSE passthrough (§2.5) — no DONE-filter, no transform; forward `function_call_arguments.*` verbatim.
- **Headless harness**: drive real `codex.exe` via `codex exec --json -c model_providers.<id>.base_url=.../codex` (Track-B capture, Task 3.4, still to run live).

**Explicitly NOT needed** (findings rule out): OpenAI-Chat↔IR translation; a streaming state machine; `[DONE]` filtering; `apply_patch` custom→function rewrite; WebSocket transport handling.

### 4.4 `pipeline-design.md` §3 correction
§3 assumed the OpenAI/Codex client needs OpenAI-**Chat**↔IR translation (its
6-translator hub-IR matrix). **Evidence refutes this**: Codex is Responses-only
(§1.1, confirmed in source — `WireApi` has one variant), Copilot exposes native
`/responses` (§1.2), and the probe shows near-passthrough (§4.2). The Codex
client is a **native-`/responses` passthrough path**, structurally parallel to
Claude Code → `/v1/messages`, not a translation target. `docs/pipeline-design.md`
§3 should be updated accordingly (tracked as a task in the follow-up change).
