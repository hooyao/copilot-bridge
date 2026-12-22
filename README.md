# copilot-bridge

[![CI](https://github.com/hooyao/copilot-bridge/actions/workflows/ci.yml/badge.svg)](https://github.com/hooyao/copilot-bridge/actions/workflows/ci.yml)
[![Release](https://github.com/hooyao/copilot-bridge/actions/workflows/release.yml/badge.svg?event=push)](https://github.com/hooyao/copilot-bridge/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/hooyao/copilot-bridge)](https://github.com/hooyao/copilot-bridge/releases/latest)

Use your **GitHub Copilot** subscription as the model backend for **Claude Code**,
**Codex**, **Gemini CLI**, **Antigravity CLI**, and **Pi**. copilot-bridge exposes
the native APIs these clients use.

```
Claude Code     ──► /claude/v1/messages      ┐
Codex           ──► /openai/responses        ├─► copilot-bridge ─► GitHub Copilot
Gemini CLI, agy ──► /gemini/v1beta/models/... ┤
Pi              ──► Copilot Bridge provider ┘
```

The `/cc` and `/codex` prefixes remain compatible aliases. OpenAI Responses
models from Microsoft and OpenAI share `/openai/responses`.

The OpenAI Images API is available under `/openai/images/...`,
`/v1/images/...`, and the legacy `/codex/images/...`. Copilot's
`gpt-image-2.5-flare` has been live-verified for generation and multipart
editing. Availability depends on the Copilot account. This is an image model,
not a Codex text model or a Codex picker entry. For example, with the OpenAI
Python SDK:

```python
import base64
from pathlib import Path
from openai import OpenAI

client = OpenAI(base_url="http://localhost:8765/v1", api_key="unused", timeout=240)
result = client.images.generate(model="gpt-image-2.5-flare", prompt="A red circle on a white background", size="1024x1024")
Path("image.png").write_bytes(base64.b64decode(result.data[0].b64_json))
with open("image.png", "rb") as image:
    edited = client.images.edit(model="gpt-image-2.5-flare", image=image, prompt="Make the circle blue")
Path("edited.png").write_bytes(base64.b64decode(edited.data[0].b64_json))
```

The Images routes forward payloads and upstream errors without model-profile or
routing-location rewrites. The configured upstream first-byte timeout applies;
the raw response stream has no bridge keepalives or stream-idle timeout.

Codex's [native image tool](https://learn.chatgpt.com/docs/image-generation)
can use the bridge for both generation and edits. It requires a Codex ChatGPT
login: API-key-only Codex sessions did not expose the native tool in the tested
client. Configure a separate provider without deleting your existing one:

```pwsh
copilot-bridge config codex --native-images
```

Restart Codex after configuring it. This opt-in uses Codex's OpenAI
authentication, disables request compression, and keeps the existing
`copilot-bridge` provider intact. The bridge still authenticates independently
to Copilot. The stock `Routing.ImageModelAliases` maps Codex's `gpt-image-2`
request to `gpt-image-2.5-flare`; edit or clear that array to change or disable
the mapping. Copilot's Responses API rejected its separate hosted
`image_generation` tool in the tested account.

It ships as a single ~14 MB native executable with **no .NET runtime to install**,
for win-x64, win-arm64, linux-x64, and osx-arm64.

## Why use it

- **One Copilot subscription.** Point Claude Code at `/claude` and Codex
  at `/openai`. Both use your Copilot plan.
- **Claude Opus 5.5 with native 1M context.** Copilot exposes
  `claude-opus-5.5`; Claude Code's `claude-opus-5-5` normalizes to that id.
  Other Claude ids returned `model_not_supported` on the account used for the
  September 2026 sync. Codex runs on Copilot's gpt-5.x plus **GPT-6 Astra,
  Luna, Sol, and GPT-6.2 Astra/Sol**. Fresh installs route the
  reviewed `gpt-5.6-sol` Codex client identity to `gpt-6-astra`; the gpt-5.6 profiles remain
  (`gpt-5.6-luna` / `gpt-5.6-sol` / `gpt-5.6-sol-fast` /
  `gpt-5.6-luna-utility`), with Luna/Utility/Sol Fast direct and Sol restored to direct by
  clearing the route. Exact `gpt-6-luna` and `gpt-6-sol` are also available to
  Codex through reviewed official catalog supplements whenever the selected
  client catalog does not yet contain those exact slugs.
  Live model-catalog discovery replaces Codex's older bundled context ceiling.
- **Run Claude Code on a GPT model.** One `Routing.Locations` rule points
  `claude-opus-5.5` at `gpt-5.6-sol`; the bridge translates the full Anthropic
  tool-use protocol to and from the Responses API, so an agentic session runs end
  to end. See [Configuration](#configuration-appsettingsjson).
- **Handles the wire-shape mismatches for you.** It strips beta headers Copilot
  rejects (e.g. `advisor-tool-2026-03-01`) and reshapes each request to the
  reasoning-effort, thinking, and context limits the *target* model actually
  accepts — which often differ from its docs. A new Claude model with no profile
  yet forwards under the closest known one if it's similar enough; a too-unfamiliar
  id gets a clear 400 instead.
- **Keeps a flaky backend from hanging your client.** The bridge auto-repairs
  leaked tool calls / control markers, breaks degenerate runaways (endless or
  repeated output), and caps the wait on a stalled Copilot with inactivity
  timeouts — surfacing each as a clean retry, a `504`, or a terminal error the
  client understands, rather than a hang. Tunable under `Pipeline` (below).

## Install & run

1. **Download** the archive for your OS from the
   [Releases page](https://github.com/hooyao/copilot-bridge/releases) — `.zip`
   for Windows, `.tar.gz` for Linux/macOS, plus an unsigned `.pkg` installer for
   macOS. **Extract it, keeping `copilot-bridge(.exe)` and `appsettings.json`
   together** — the bridge loads its config from its own folder.

   > **macOS only:** the binary is unsigned, so the first run is blocked by
   > Gatekeeper. Clear the quarantine flag once:
   > `xattr -dr com.apple.quarantine ./copilot-bridge` (or the install directory
   > for the `.pkg`), then run normally.

2. **Start it — just double-click `copilot-bridge.exe`** (or run it from a
   terminal). It starts the server on port **8765**. On the **first run** it
   prints a **GitHub device-code URL and a code**:

   ```
   To authorize, open https://github.com/login/device and enter code: ABCD-1234
   ```

   Open that URL in your browser, enter the code, and approve. By default, fresh
   logins use the official GitHub Copilot Plugin App's public Device Flow **inside
   the bridge**—no `gh` executable or client secret is required. The resulting
   version-3 credential is exchanged through `/copilot_internal/v2/token`, matching
   the official Copilot client.

   To isolate logins under another public OAuth App, use the prominent top-level
   section in `appsettings.json`:

   ```jsonc
   "Authentication": {
     "UseCustomAppId": true,
     "CustomAppId": "Ov23liSD97ZYGfIEHAZE"
   }
   ```

   The stock switch is **false** and the shown custom ID is prefilled. A custom App
   must have GitHub Device Flow enabled; Marketplace publication is not required.
   The client ID is public, not a client secret. Do not put the official Copilot
   Plugin client ID in `CustomAppId`; leave `UseCustomAppId` false to use that
   provider. If Device Flow is disabled, login reports GitHub's
   `device_flow_disabled` error. After changing it, restart and run
   `copilot-bridge auth login`: the new version-4 credential goes directly to
   `https://api.githubcopilot.com` and never enters the internal token-exchange
   endpoint. Its CAPI requests use GitHub Copilot SDK's `copilot-developer-cli`
   integration identity; older credential versions retain `vscode-chat`. The setting
   controls only the next login; it never silently rewrites an
   existing credential.

   The bridge saves one versioned `github_credentials.dat` beside the executable,
   encrypted by default. Set `Authentication.EncryptCredentials` to `false` in
   `appsettings.json` to store the complete credential as plaintext JSON instead.
   Restart after changing it. Existing files are not converted: a format mismatch
   preserves the file and tells you to run `copilot-bridge auth login` to replace it.
   With encryption enabled, an upgrade migrates the richer `github_credentials.v2.dat` or,
   when that cannot be read, `github_token.dat`; it verifies the new file before
   deleting both old files. A migrated version-1 Copilot Plugin credential keeps
   working and refreshing without login until GitHub genuinely rejects it. The next
   explicit `auth login` replaces it with the provider selected above: version 3 for
   the default official App, or refreshable direct version 4 for a custom App.
   Existing version-2 `gho_` direct credentials remain supported.
   (On Windows,
   double-clicking opens a console window that shows the URL and live log.)

3. Leave it running. Now point your CLI at it.

## Point Claude Code at the bridge

**One step — let the bridge write it for you:**

```pwsh
copilot-bridge config cc --scope global   # ~/.claude/settings.json
copilot-bridge config cc --scope repo     # ./.claude/settings.local.json (this repo only)

copilot-bridge config cc --dry-run        # preview only the keys it would change
copilot-bridge config cc --port 9000      # override the port from appsettings.json
copilot-bridge config status                       # show where each client points + any drift
```

`config claude-code` is an alias of `config cc`. Both write the `/claude` base URL.

The command is connection-only. It updates `ANTHROPIC_BASE_URL`, fills the
required non-secret `ANTHROPIC_AUTH_TOKEN` placeholder only when that key is
absent, and preserves every timeout, retry, watchdog, 1M/first-party, telemetry,
and fallback value. The port comes from `appsettings.json` (`Server.Port`) unless
you pass `--port`. Add `--show-content` to a `--dry-run` to print the full merged
file — it includes your other settings, so avoid it in shared logs.

**Or do it by hand** — add an `env` block to `.claude/settings.local.json` (or
your global `~/.claude/settings.json`). Claude Code reads this file as **strict
JSON**, so it must not contain comments:

```json
{
  "env": {
    "ANTHROPIC_BASE_URL": "http://localhost:8765/claude",
    "ANTHROPIC_AUTH_TOKEN": "dummy"
  }
}
```

- `ANTHROPIC_AUTH_TOKEN` — unused (the bridge authenticates with your GitHub
  token), but Claude Code requires *something* set.
- Optional Claude Code behavior keys such as
  `CLAUDE_STREAM_IDLE_TIMEOUT_MS`, `CLAUDE_BYTE_STREAM_IDLE_TIMEOUT_MS`, and
  `API_TIMEOUT_MS` remain your settings. The bridge reports them beside its own
  independent budgets but never derives or writes them. Claude Code reads `env`
  at process start, so restart it after editing those values. See
  [Long-thinking timeouts](#long-thinking-timeouts).
- `_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL` and `DISABLE_ERROR_REPORTING` are
  likewise user-owned. See [`docs/context-window.md`](docs/context-window.md)
  before opting into their context-window and telemetry effects.

Select `claude-opus-5-5` in Claude Code. The bridge normalizes it to Copilot's
`claude-opus-5.5`. Other Claude models depend on Copilot account access.

## Point Codex at the bridge

**One step:**

```pwsh
copilot-bridge config codex
```

**Upgrading from an older bridge?** Run that command again, then fully restart
Codex. The current config adds command-backed provider auth, which is the signal
Codex uses to fetch `GET /codex/models?client_version=...`; an already-running
Codex process or a legacy provider block keeps the old bundled catalog.

This edits `$CODEX_HOME/config.toml` (default `~/.codex/config.toml`) in place,
preserving every unrelated table, comment, and literal — it only repoints
`model_provider` and surgically upserts the bridge provider's `name`, `base_url`,
`wire_api`, and nested command-auth fields. Existing provider timeout, retry,
WebSocket, query, and header fields remain untouched, as do rival providers and
explicit context/auto-compact overrides.
The auth command emits a stable public sentinel only; your GitHub/Copilot token
stays inside the bridge's `AuthService` and is never written to Codex config.
If an existing provider expresses `auth` as an inline table or dotted keys, the
command refuses to append a conflicting explicit auth table and names the
`[model_providers.copilot-bridge.auth]` shape to convert to; it never writes an
invalid TOML merge.
This bridge command intentionally targets the global file, so it has no `--scope`;
Codex project/profile/CLI layers can still affect a particular future process.
`--dry-run` and `--port` work the same as above.

For **direct routes** to the official-catalog-backed 1M-class gpt models
(`gpt-5.6-luna`, `gpt-5.6-sol`, and `gpt-6.1-sol`),
Copilot reports **1,050,000 total context**, **922,000 maximum prompt**, and
128,000 maximum output. With those validated target limits, the bridge advertises
1.05M total context and auto-compaction at **778,000 tokens**. This reserves one
maximum-size reply returning as history plus a 16,000-token margin, while retaining
the lower percentage ceilings and whole-thousand rounding. Output-heavy small
windows that cannot fit the reserve keep the existing positive percentage policy.
Explicit user context overrides are preserved and may select a smaller window.

For **`gpt-6.3-astra`**, Copilot advertises 1,050,000 tokens for both total
context and maximum prompt, with up to 128,000 output tokens sharing that
window. The bridge advertises **1,050,000** for both Codex context fields
and sets auto-compaction at **892,000 tokens**. Codex applies its own 95%
factor and reports **997,500 effective tokens**. See the
[context window verification](docs/context-window.md).

The shipped `gpt-5.6-sol -> gpt-6-astra` location is an **alias**, so the direct-Sol
778,000 example does not describe that default route. Its catalog limits come from
Astra's validated target metadata. If the validated target limits are missing or
internally inconsistent, the alias is hidden rather than advertised with Sol's
capacity; direct Astra selection retains its reviewed baseline resource in that
case. See [routing configuration](docs/routing.md).

Copilot reports the direct Sol limits for `gpt-5.6-sol-fast` and labels it
**Internal only**. The bridge accepts it when selected explicitly
(`codex exec -m gpt-5.6-sol-fast ...` or
`model = "gpt-5.6-sol-fast"`), but does not synthesize it into `/codex/models`:
that endpoint preserves complete model behavior only from the exact official
Codex catalog, which does not currently publish the internal slug.

`gpt-6.1-sol` is available for direct selection and is also included in the
bridge's reviewed supplemental Codex catalog. Some installed Codex builds omit
it from their bundled picker catalog; with command-backed provider auth, the
bridge adds its complete official Codex model resource to `/codex/models` when
the exact client catalog lacks it. Restart Codex after upgrading the bridge so
the model picker refreshes. Availability still depends on the active Copilot
account's live model access. Its picker offers low, medium, high, xhigh, and
max reasoning; Copilot rejects Ultra for this exact id, so the bridge removes
that choice from projected metadata while preserving the official source record.

The 2026-10-27 reconciliation adds exact Responses support for `gpt-5.4-nano`,
`gpt-6.1-terra`, and `mai-code-2-flash`. Terra also has a complete official
Codex catalog supplement, so `/codex/models` offers it to clients whose own
catalog predates it, with low/medium/high/xhigh/max reasoning (Ultra is rejected
by Copilot). Nano and MAI 2 can be selected explicitly; no complete official
Codex resource was found for either, so the bridge does not invent picker
entries.

The 2026-11-18 reconciliation adds `gpt-6.2-astra`, `gpt-6.2-sol`,
`gpt-5.6-luna-utility`, and `mai-code-2`, bringing the Responses catalog to
16 exact profiles. Both GPT-6.2 ids have complete official picker resources
(minimum Codex version 0.166.0) with low/medium/high/xhigh/max reasoning;
Copilot rejects Ultra. Both GPT-6.2 models currently share GPT-6.3 Astra's
window and compaction threshold. Utility and MAI-Code 2 work by explicit id
without a picker entry. Real Codex multi-tool tasks verified all four.
Exact live `model_not_supported` responses retire `gpt-5.4`, `gpt-5.4-mini`,
`gpt-5.5`, `gpt-5.6-terra`, and `gpt-5-mini`. Grok 4.7 now has a direct
Responses route. The bridge forwards tool fields and upstream errors unchanged.
This route has no native Codex tool compatibility or picker guarantee.
Claude models were excluded from this reconciliation.

The 2026-12-14 reconciliation adds exact `gpt-6.3-astra` as the 17th
Responses profile. Codex 0.177.4 verified picker selection, Code Mode tools,
Persistent reasoning, and a spoken-audio attachment. Responses callers can also
return frames for a client-side video read. Copilot rejects Fast service tiers
and the public OpenAI background request. See the [verification report](docs/model-sync-2026-12-14-verification.md).

**Or do it by hand** — edit `~/.codex/config.toml`, set the default model +
provider at the top and add the provider block:

```toml
model = "gpt-6.2-sol"
model_provider = "copilot-bridge"

[model_providers.copilot-bridge]
name = "copilot-bridge"
base_url = "http://localhost:8765/openai"
wire_api = "responses"

[model_providers.copilot-bridge.auth]
command = "/absolute/path/to/copilot-bridge"
args = [ "auth", "provider-token" ]
timeout_ms = 5000
refresh_interval_ms = 0
```

The command path differs for native and `dotnet <dll>` development installs, so
`copilot-bridge config codex` is strongly preferred over hand-editing.

The plaintext collaboration workaround for Copilot's
`Encrypted function output content could not be decrypted or decoded.` error is
enabled by default for native Codex subagents. Both the packaged configuration and
the runtime default enable it, including older configurations that omit the key.
To disable it explicitly, merge this setting into the existing `Codex` section:

```json
{ "Codex": { "PlaintextCollaboration": { "Enabled": false } } }
```

It preserves complete new spawn/message/follow-up tasks by using Codex's explicit
plaintext dispatch over the existing HTTPS connection. It supports stateless
native `/codex/responses` requests and preserves existing encrypted history.
0.5.26-beta shipped this option as false: if that value remains in an existing
configuration, remove the override or set it true. Restart the bridge and start a
fresh task after changing it; old ciphertext cannot be recovered. The bridge also
surfaces the confirmed decryption error and its machine code when Copilot puts
them after an empty failed SSE terminal.

## Point Gemini CLI or Antigravity CLI at the bridge

Start the bridge, then configure the terminal client you use.

```powershell
copilot-bridge config gemini-cli
copilot-bridge config antigravity
```

Run the printed launcher with `--model gemini-4-carbon`,
`--model gemini-4-hydrogen` or `--model gemini-4-neon`. List the models
available to your login at `GET /gemini/v1beta/models`. On Windows with the
default Gemini CLI configuration, run the following command.

```powershell
pwsh -File "$env:USERPROFILE/.gemini/copilot-bridge.ps1" --model gemini-4-neon
```

The launcher supplies the local Gemini API endpoint, `v1beta` API version,
and placeholder key for the client process. `config gemini-cli` selects
Gemini API key authentication in Gemini CLI's user settings. The Antigravity
launcher selects the Gemini provider via the CLI's session settings. Use
`--port` to override the configured port and `--dry-run` to preview the edits.
`config status` shows connection drift. Google exposes the custom endpoint in Antigravity CLI
(`agy`). [Antigravity model configuration](https://antigravity.google/docs/models/)

For Claude Code and Codex, use their standard bridge configurations and
select a Gemini model by its exact ID.

```powershell
claude --model gemini-4-carbon
codex --model gemini-4-hydrogen -c 'model_reasoning_effort="low"'
```

The Gemini paths support text and local tools. Use the explicit model parameter
in Codex. Carbon accepts low, medium and high reasoning. Hydrogen and Neon
also accept xhigh via Chat Completions. The native Gemini gateway caps Carbon
output at 64,000 tokens, including Antigravity's default request for 65,536.
[Neon protocol and client verification](docs/gemini-neon-verification.md)

## Point Pi at the bridge

Install the provider once, then keep the bridge running while you use Pi.

```powershell
copilot-bridge config pi
copilot-bridge serve
```

In another terminal, run `pi --list-models copilot-bridge` or start `pi` and
open `/model` directly. Skip Pi's `/login` for Copilot Bridge. The bridge handles
GitHub authentication and Pi needs no personal API key. Search for `copilot-bridge` and press Enter to select a model.
`config pi` makes Copilot Bridge the default provider for new sessions. It keeps
your previous model ID when that ID is selectable on this account; otherwise it
chooses the first live model. Press Ctrl+S in the picker to save a different default.
To select a listed model directly,
use its full ID, for example `pi --model copilot-bridge/gpt-6.3-astra`.

`config pi` installs `~/.pi/agent/extensions/copilot-bridge.ts` and respects
`PI_CODING_AGENT_DIR`. It updates only `defaultProvider` and `defaultModel` in
`settings.json`. Obsolete managed bridge entries in `models.json` are backed up
and removed so they cannot add stale picker rows; unrelated providers and settings
are preserved. A custom conflicting bridge entry is reported without overwriting it.
Use `--dry-run` to
preview the installation and `--port` to match a custom listener. Start a new Pi
session after configuration to use the saved default. In an existing session,
run `/reload` to load the provider. Keep extension discovery enabled.

Default selection uses the running bridge's catalog, or the same authenticated
catalog through the bridge's auth facade when its listener is offline. If neither
can supply a selectable model, configuration still installs the extension and
provider preference, reports the unresolved default, and exits nonzero. Sign in,
start the bridge and rerun `config pi` to complete setup. Rerun it if a saved
default later disappears from the account. Explicit CLI and project overrides
retain their normal Pi precedence.

The extension fetches `GET /pi/models` from the running bridge at startup and
when Pi refreshes the picker. The bridge shares one bounded discovery refresh
across callers and serves its most recent account catalog while updating it in
the background. A cold upstream discovery has a 15-second budget. The managed
extension and `config pi` allow 20 seconds for the local `/pi/models` request.
In Pi 1.10, `/model` itself cancels its refresh after 15 seconds and shows cached
models. Reopen the picker if its first refresh times out near the bridge's
deadline. If upstream discovery fails, the bridge can retry after the shared
cooldown (default five minutes). Inference requires a running bridge. Reopen
`/model` after starting a previously offline bridge.
Reselect the model after account or capability changes so the active session uses
the updated limits and reasoning choices.
If the list is empty, check that the running bridge includes this endpoint,
is signed in, and matches the port shown by `copilot-bridge config status`.

The picker shows only models enabled for selection by Copilot with a supported
route and usable token limits. OpenAI Responses and Chat Completions use
`/openai`, and Anthropic Messages uses `/claude`. Gemini prefers
`/gemini/v1beta` when Copilot advertises Interactions. If Copilot lists
only Chat Completions for Gemini, Pi uses `/openai/chat/completions` with
the same ID. For example, `pi --list-models copilot-bridge` shows
`gemini-4-neon` on either route with low, medium, high and xhigh thinking.
Pi's Gemini adapter requests automatic tool selection on this provider. If a
translated Responses stream is interrupted, Pi can retry the failed turn using
its own retry settings.
The provider uses Pi's native local authentication, so an empty or stale saved
Pi API key cannot hide the models or replace the local placeholder. Refreshes
publish only after Pi accepts their generation; cancelled refreshes retain the list.
The displayed dollar cost is zero because Copilot supplies no per-token prices.
Copilot usage and billing still apply.

Hidden legacy GPT aliases can still be addressed directly through
`POST /openai/chat/completions`. Copilot may resolve an alias to another model.
Embedding clients can use `POST /openai/embeddings` with
`text-embedding-3-small`, `text-embedding-3-small-inference` or
`text-embedding-ada-002`. Embedding and image models stay out of Pi's chat list.

## Configuration (`appsettings.json`)

The file next to the executable. Everything below has a sensible default — you
only touch it to tune. Each detector row is toggled by its own `Enabled` flag
(default `true`); set `Enabled: false` to turn that detector off entirely.
**Changes take effect on restart.**

| Key | Default | What it does |
| --- | --- | --- |
| **`Server.Port`** | `8765` | Listen port. Change it and update `base_url` in your CLI config to match. |
| **`Server.MaxRequestBodySizeBytes`** | `104857600` (100 MiB) | Maximum inbound request body for every bridge endpoint. The finite default gives image-heavy Codex conversations room beyond Kestrel's 30 MB default. Raising it increases worst-case per-request memory use and does not compact client history; restart after changing it. |
| **`Codex.PlaintextCollaboration.Enabled`** | `true` | Default-on workaround for Copilot encrypted native Codex task failures, also enabled when the key is omitted. Set false to disable. Preserves new collaboration messages using explicit plaintext dispatch over HTTPS; changing it requires a bridge restart and fresh task. Existing ciphertext is preserved; active stateful continuation is rejected. |
| **`Codex.ModelCatalog.Enabled`** | `true` | Map Codex-native `GET /codex/models` discovery so command-auth Codex can learn reviewed live Copilot context limits. Set `false` to remove only the metadata route and fall back to Codex's bundled catalog; `/codex/responses` inference remains available. |
| **`Codex.ModelCatalog.LiveOverlayFailureCooldownSeconds`** | `300` | Exact process-local delay after a failed live Copilot `/models` overlay refresh. During it, catalog polls serve the reviewed baseline or stale last-known-good overlay without another upstream call or warning; at expiry one shared retry is allowed. Range 1–3600. This metadata control never delays or disables `/codex/responses` inference, and restart permits an immediate retry. |
| **`Codex.ModelCatalog.SourceTtlHours`** | `24` | How often an exact-version official Codex catalog is checked for source changes. Microsoft `HybridCache` supplies the process-memory level and per-version request coalescing; the validated file remains available stale when GitHub is unavailable. Range 1–168. |
| **`Codex.ModelCatalog.CacheDirectory`** | OS per-user cache | Optional absolute persistent-cache override. Records are keyed by the complete stable/prerelease client version, bounded by `RetentionDays` (90) and `MaxRetainedVersions` (32). |
| **`Codex.ModelCatalog.SourceTimeoutSeconds` / `MaxSourceBytes`** | `10` / `4194304` | Bound anonymous exact-tag GitHub raw downloads. A cold failure affects only `/codex/models`; inference remains available and Codex keeps its bundled catalog. |
| **`AutoUpdate.EnableAutoUpdate`** | `true` | Check GitHub Releases once, synchronously, before binding the port; prompts `Install this update now? [y/N]` and installs only on an interactive `y`. Offline/non-interactive just logs and starts current. Set `AllowBetaUpdates` to `true` (default `false`) to also consider prereleases. Maintenance commands and `*-dev` builds never check. → [`docs/auto-update.md`](docs/auto-update.md) |
| **`Codex.ModelCatalog.BuiltinFallbackEnabled`** | `true` | OpenAI ships Codex clients before tagging the matching release, so a brand-new client's exact tag can legitimately 404 (desktop reported `0.147.0` while `rust-v0.147.0` did not exist). When on, that **confirmed absence** is answered from a catalog snapshot bundled into the bridge at build time — still uplifted with live Copilot limits — instead of a metadata error. Only a definitive 404 qualifies: timeouts, throttling, and server errors still fail closed. The snapshot is never cached and never outranks a validated entry, so a tag published later always wins. Set `false` for strict exact-version-only behavior. |
| **`Codex.ModelCatalog.AbsenceTtlHours`** | `6` | How long one confirmed 404 is trusted before re-checking whether that tag has been published. Must be ≥ 1; it is clamped to `SourceTtlHours` when that is lower, so an existing shorter source TTL keeps working untouched. Lower adopts a newly published tag sooner at the cost of more requests; higher keeps a client on the bundled snapshot longer after its real catalog goes live. |
| **`Tracing.Enabled`** | `false` | Dump every request/response as JSON under `request-traces/`. Contains full prompts — turn back off after debugging. |
| **`Pipeline:Detectors:ResponseLeakGuard`** | on | Auto-repairs a leaked tool call / Claude Code control envelope by forcing a clean retry. Turn off individual `Signatures` (`Invoke`, `TaskNotification`, `TeammateMessage`, `Channel`, `CrossSessionMessage`, `Tick`, `SystemReminder`) to clear a false positive — the retry error names the exact switch. `Signal` (`OverloadedError`/`ApiError`) picks the retry error surface. `BufferScannableBlocks: true` withholds each `text`/`thinking` block until scanned so a leak in one never reaches the client (`tool_use` blocks still stream live; default relays until detection). |
| **`Pipeline:Detectors:RunawayGuard`** | on | Circuit-breaker for degenerate output; forces a retryable `overloaded_error`. Thresholds: `MaxDeltaBytes` (12 MiB), `MaxDeltaCount` (20000), `RepetitionWindow`/`RepetitionMinUniqueRatio` (500 / 0.05), `RepetitionMaxConsecutiveRepeat` (50). Fix a false trip by **raising** the threshold, not disabling. |
| **`Pipeline:UpstreamTimeout`** | on | Exact independent bridge values: `FirstByteTimeoutSeconds` (240) bounds response headers per send; `StreamIdleTimeoutSeconds` (240) bounds each parsed upstream SSE event gap; `KeepAliveIntervalSeconds` (15) schedules downstream pings after the first upstream event. `<= 0` disables that timer. No margin, clamp, fallback, coarse HTTP cap, or client-config rewrite is applied. `StreamIdleAction` (`Retry`/`Truncate`) and `StreamIdleSignal` (`OverloadedError`/`ApiError`) govern mid-stream surfacing. See [Long-thinking timeouts](#long-thinking-timeouts). |
| **`Pipeline:Detectors:ToolInputValidation`** | observe-only | Validates `tool_use` input against the tool schema and flags `tool_input_invalid=true`, but does **not** abort — Claude Code self-heals. Set `MalformedJsonAction` / `SchemaViolationAction` to `AbortOverloaded`/`AbortApiError` only for a backend that doesn't; `PreserveStream` then picks delta-before-error (`true`) vs buffer-for-a-real-HTTP-error (`false`). |
| **`Routing.Locations`** | `gpt-5.6-sol → gpt-6-astra` | nginx-style per-request model/header rewrites. Fresh installs use Astra for the flagship Codex identity and map legacy `none`/`minimal` effort to `low`; upgraded installations retain their existing whole array. See below. |

Catalog resolution is visible in the always-on bridge log as one structured line
containing the exact version, `cache=memory|disk|source-200|source-304|stale`,
freshness, source/validation outcome, elapsed time, and abbreviated digest/ETag.
Catalog bodies and GitHub/Copilot authorization values are never logged.

**`Routing.Locations`** on a fresh install routes the exact flagship client identity
to Astra. OpenAI's migration guide and live Copilot agree that Astra rejects
`none`/`minimal`, so both map to `low`; the other accepted efforts pass unchanged:

```jsonc
{
  "When": { "Model": "gpt-5.6-sol" },
  "Use":  {
    "Model": "gpt-6-astra",
    "EffortMap": { "none": "low", "minimal": "low" }
  }
}
```

Luna, Terra, and Sol Fast remain direct. Update config migration preserves the
existing complete Locations array, so an upgraded installation with `[]` must add
this block explicitly. The alternative disabled `_Locations_disabled` example still
shows Claude Code → GPT routing; replace the active array or merge that entry if you
want both. Full syntax is in [`docs/routing.md`](docs/routing.md).

The disabled example matches `claude-opus-5.5` after the client id is normalized.
It targets `gpt-5.6-sol` directly; Locations are first-match-wins and do not
chain through the stock GPT-5.6 → Astra rule.

## Long-thinking timeouts

**Symptom:** a deep-thinking turn (`opus-5.5` at `effort=max`, a big analysis
prompt) dies part-way with `API Error: Stream idle timeout - no chunks received`,
or the bridge logs a `504` a few minutes later.

**Cause:** Copilot sends no keepalive while a model is thinking. Extended
reasoning can put *nothing* on the upstream wire for minutes. The bridge and each
client have independent clocks over different portions of that wait.

At startup, place these values side by side:

| Layer | Native setting | Scope |
|---|---|---|
| Bridge | `FirstByteTimeoutSeconds` | Upstream response headers per send attempt |
| Bridge | `StreamIdleTimeoutSeconds` | Each complete parsed upstream SSE event gap |
| Bridge | `KeepAliveIntervalSeconds` | Downstream ping interval after the first upstream event; not a timeout |
| Claude Code | `CLAUDE_STREAM_IDLE_TIMEOUT_MS` | Parsed SSE event idle |
| Claude Code | `CLAUDE_BYTE_STREAM_IDLE_TIMEOUT_MS` | Byte-stream idle |
| Claude Code | `API_TIMEOUT_MS` | One normal or after-stream-error request attempt |
| Codex | provider `stream_idle_timeout_ms` | Parsed SSE event idle |
| Codex | provider request/stream retry keys | Additional retry counts, not durations |

The bridge uses every positive appsettings value exactly and treats `<= 0` as
disabled. It adds no hidden headroom and never copies a bridge number into either
client. Edit the native client settings yourself, then restart that client when
its configuration model requires it. Running `config cc` or
`config codex` later preserves those behavior values.

Keepalive helps only after the first genuine upstream event and only while a
complete ping reaches the downstream socket. It does not reset the bridge's
upstream idle deadline, and whole-response buffering prevents it from protecting
the client mid-turn. The first-event gap therefore remains an unprotected
comparison; equal client/bridge deadlines are a race.

The header wait, first event, later event gaps, buffered body, request attempts,
sampling attempts, and whole turn are different scopes. A retry starts a new
attempt, so there is deliberately no fabricated whole-turn timeout. Exact client
defaults, source links, phase composition, and diagnostic guidance:
[`docs/timeout-chain.md`](docs/timeout-chain.md).

## Limitations

The bridge forwards whatever Copilot's API accepts — a curated subset of the
native Anthropic surface. A few things differ from a paid Anthropic/OpenAI plan:

- **Native Claude model support is currently unverified.** The project's
  GitHub Copilot test account no longer has access to Claude models, so we
  currently cannot run the live Claude-to-Claude regression. Claude Code
  using `gemini-4-neon` passed its live tool-use test.
  [Verification report](docs/gemini-neon-verification.md)

- **Claude Code's built-in WebSearch doesn't work.** It relies on Anthropic's
  server-side search, which Copilot exposes on no model; the bridge returns a
  friendly error. **Workaround:** use a search MCP server (via `--mcp-config` or
  `.mcp.json`) and disable the built-in WebSearch tool. Other MCP tools flow
  through transparently.
- **Opus 5.5 thinking is always on.** Copilot accepts `low` through `max`
  effort, including `xhigh`, but rejects `thinking:enabled` and
  `thinking:disabled`. The bridge converts those older shapes to adaptive;
  an explicit disabled request uses `effort:low` to limit reasoning cost.
  Forced `tool_choice:any/tool` also becomes `auto`, preserving the parallel
  tool setting. On the Codex side effort support is per-model: most gpt-5.x
  models accept up to `xhigh` and the **gpt-5.6**
  models (`luna`/`sol`/`sol-fast`/`luna-utility`) also accept `max`,
  while `mai-code-1.1-flash` tops out at `high` (no `xhigh`). The
  bridge strips (or clamps) an effort the target rejects instead of letting it fail.
- **A model refusal can trigger Claude Code's fallback.** Opus 5.5 may return a
  `refusal` stop reason even on a simple tool task. Claude Code can retry that
  turn on `claude-opus-4-8`; if that older model is unavailable on your Copilot
  account, its retry receives `model_not_supported`. The bridge passes through
  the refusal and fallback request; an unavailable fallback cannot answer it.
- **Codex 1.05M is total context, not prompt capacity.** The current backend
  maximum prompt is 922k and the bridge's safe auto-compact threshold is 898k.
  Official Codex catalogs are resolved from the exact complete client version
  (corroborating Codex's three-part query with its complete prerelease User-Agent)
  through Microsoft `HybridCache` memory, persistent disk, then the matching
  `openai/codex` release tag.
  The 24-hour TTL only controls when the source is rechecked. If GitHub is
  temporarily unavailable but a validated exact-version disk record exists, the
  bridge serves it stale. On a cold miss, only `/codex/models` fails and Codex
  keeps its own bundled catalog; `/codex/responses` inference remains available.
- **Resume drops the `[1m]` flag back to 200k.** Claude Code stores the 1M toggle
  in the model string (`opus[1m]`), which isn't persisted across `--resume`. The
  backend still serves the larger window, but Claude Code's own auto-compaction
  triggers at 200k until you re-select `opus[1m]`. See
  [`docs/context-window.md`](docs/context-window.md).
- **Startup can observe only global client files.** It cannot know the repo/env
  values of a future Claude process or the project/profile/CLI context of a future
  Codex process. The report labels that boundary and never rewrites a timeout.
  Claude Code reads `env` at process start, so a running session keeps its prior
  user-selected values until restarted. See [Long-thinking
  timeouts](#long-thinking-timeouts).
- **Cost counts against your Copilot subscription.** The bridge has no Anthropic
  key and never falls back to `api.anthropic.com`.
- **Token storage is weaker off Windows.** With `Authentication.EncryptCredentials=true`
  (the default), Windows uses OS-owned **DPAPI** while Linux/macOS use
  **AES-256-CBC + HMAC** with a key derived from machine id + username (no OS
  keystore — so it works headless and stays AOT-clean). It protects the token
  file from being copied off the host, but a local attacker running as you on the
  same host could re-derive the key. Setting it to `false` stores readable access and
  refresh tokens in the credential file. Full threat model in
  [`docs/token-storage.md`](docs/token-storage.md).

---

# Development

## Architecture

Every request runs through one typed pipeline whose intermediate representation
is the **Anthropic Messages API**. Each stage is a single-purpose transformation;
new clients and backends extend the pipeline instead of rewriting the core. The
full architectural contract (pipeline + client adapters + upstream strategies +
diagnostic tracer) is in
[`docs/pipeline-design.md`](docs/pipeline-design.md), and the protocol facts
driving each stage are in
[`docs/copilot-api-research.md`](docs/copilot-api-research.md).

The request pipeline for `Pipeline<MessagesRequest>`:

```
ModelRouter → AssistantThinkingFilter → SystemSanitize → MessagesSanitize
            → ToolsSanitize → HeadersOutbound
            → CopilotMessagesPassthroughStrategy → ResponseInspection (response side)
```

- **`ModelRouter`** normalizes the requested id, applies the first matching
  `Routing.Locations` rule, looks the result up in `ModelProfileCatalog`, then
  runs `ProfileAdjuster` to coerce the body to the target's wire contract
  (effort, thinking shape, mid-conversation `system` handling, beta strips). See
  [`docs/pipeline-design.md §7`](docs/pipeline-design.md).
- **`ResponseInspection`** runs an ordered set of response detectors in a single
  pass over the response (streaming SSE *and* one-shot `application/json`): the
  `[DONE]` filter, the model-id rewrite (restores the client-requested id for
  downstream accounting), the response-leak guard, the runaway/degeneracy guard,
  and observe-only tool-input validation. New detectors register into the same
  stage. See [`docs/pipeline-design.md §6`](docs/pipeline-design.md).

Codex requests are translated into the same Anthropic-shape IR via the T1–T4
translators and routed to Copilot's `/responses` backend — see
[`docs/codex-implementation-design.md`](docs/codex-implementation-design.md).

Per-model wire behavior is probed, not guessed: the matrix in
`tests/CopilotBridge.Playground/ModelProfileProbe.cs` feeds `ModelProfileCatalog`.
Unknown models surface a 400 + Anthropic-format error, never a silent passthrough.

## Build from source

Requires the **.NET 10 SDK** plus a C/C++ toolchain for the AOT linker on the OS
you're building for (Windows: Visual Studio C++ Build Tools; Linux: `clang` +
`zlib1g-dev`; macOS: Xcode Command Line Tools). Native AOT **cannot** cross-compile
across operating systems — you build for the OS you're on.

```pwsh
# JIT build + run (no native toolchain needed) — the fast dev loop
dotnet run --project src/CopilotBridge.Cli -- serve --port 18765

# Debug build of the whole solution
dotnet build CopilotBridge.slnx

# Single-file AOT publish (swap the RID: win-arm64 / linux-x64 / osx-arm64)
dotnet publish src/CopilotBridge.Cli -c Release -r win-x64
```

> **Windows AOT caveat:** a bare `dotnet publish` can fail the native link
> because ILC shells out to `vswhere.exe`, which isn't on `PATH` even in a VS
> developer prompt. Use **`.\build-aot.bat`** (it adds `vswhere` to `PATH`, runs
> `VsDevCmd.bat`, then publishes), or the PowerShell block documented in
> [`CLAUDE.md`](CLAUDE.md) / [`AGENTS.md`](AGENTS.md). CI images expose the
> toolchain directly, so the workflow uses a bare `dotnet publish`.

## Testing

```pwsh
# Unit tests — CI-safe, no live Copilot needed
dotnet test tests/CopilotBridge.UnitTests

# Everything except the live-Copilot integration harness
dotnet test --filter "Category!=Integration"

# Integration harness — hits live Copilot; run `auth login` first
dotnet test tests/CopilotBridge.Playground
```

Playground tests carry `[Trait("Category","Integration")]` so CI skips them.
See [`docs/routing.md`](docs/routing.md) for the routing config reference and
[`tests/harness/README.md`](tests/harness/README.md) for the end-to-end harness.

## CI & releases

CI runs the Debug build + unit tests + a Release AOT publish on `windows-latest`,
plus a cross-platform AOT gate (`ubuntu-latest`/linux-x64, `macos-15`/osx-arm64,
`windows-11-arm`/win-arm64) that publishes and smoke-tests each binary on every
push to `main`.

Pushing a **`release-X.Y.Z`** tag triggers the release workflow, which builds all
four RIDs on their own runners and publishes a single GitHub Release with every
archive (and the macOS `.pkg`) attached. Release notes are the delta since the
previous release. The version comes entirely from the tag — no file to bump.

## Diagnostics

Two log channels:

- **Runtime text log** (always on) — Serilog to console (stderr) and a
  per-startup file at `<exe-dir>/log/bridge-{YYYYMMDD-HHMMSS}.log`. One file per
  process start makes a single run trivially greppable. Levels are per-category
  in `appsettings.json`'s `Logging:LogLevel` (default `Debug` for
  `CopilotBridge.Cli`). Each request's log lines carry a trace id in brackets
  (`[20260702-032206-0001]`, the same id that names the request's trace JSON
  files), so you can follow one request end-to-end and jump to its trace. Notable
  events name their subject: a leak detection logs one `Warning` naming the
  leaked signature and subject — a tool name or a control-envelope subject such as
  `task-notification` — plus the block type, the retry signal, and the exact
  config key to disable that signature (never the leaked content).
- **Per-request audit trace** (opt-in, off by default) — set
  `"Tracing": { "Enabled": true }` to capture four JSON files per request under
  `request-traces/` (`<utc>-<seq>-{inbound-req|inbound-resp|upstream-req|upstream-resp}.json`):
  inbound headers/body, upstream URL/headers/body, all SSE events (including the
  filtered `[DONE]`), and duration. Off by default because traces contain full
  prompts — turn it on to debug a cache-hit or protocol mismatch, then off again.

### Authentication troubleshooting

Run these in order while the failure is present:

```pwsh
copilot-bridge auth status
copilot-bridge auth whoami
copilot-bridge auth copilot-status
copilot-bridge debug list-models --all
```

- `auth status` reports the single authoritative credential file, credential version,
  direct/exchanged mode, refreshability, generation, and deadlines—never token bytes.
- `auth whoami` validates (and when possible refreshes) the stored GitHub OAuth
  credential.
- `auth copilot-status` prints direct/exchanged mode, known deadlines, CAPI integration ID, and the API
  URL. Copilot Plugin credentials are exchanged for a short-lived bearer; an
  existing version-2 GitHub CLI OAuth credential and custom version-4 OAuth
  credential are direct CAPI bearers.
- `debug list-models --all` proves the resulting Copilot lease can reach CAPI and
  shows which models the current account/policy actually exposes.

Version 1 means a migrated Copilot Plugin credential and retains its full refresh
state. Version 2 means a GitHub CLI OAuth direct credential and has no separately
minted bearer deadline. Version 3 means a newly issued Copilot Plugin credential
with an explicit `oauth_client_id`. Version 4 means a configured custom OAuth App
credential used directly at CAPI; when GitHub token expiration is enabled it preserves
and rotates the eight-hour access token and refresh token using its recorded App ID.
A non-refreshable version 1 or 3 with unknown access expiry remains
valid until GitHub actually rejects it; its short-lived Copilot bearer still refreshes
in memory.

A first CAPI 403 is not treated as definitive account policy. The bridge rejects
only the bearer/endpoint generation used, obtains an already-newer or fresh lease,
and replays the same request once. Only a second 403 is classified as terminal
policy/entitlement; mixed 401/403 sequences still get one replay total. This is why
restarting could repair the reported `forbidden` incident: restart discarded the
stale process-local bearer. A catalog warning saying capacity is degraded refers
to `/codex/models` metadata only; the endpoint serves a safe baseline/stale overlay
during its configured cooldown, and inference remains independent.

If `whoami` and the token exchange/direct CAPI both report GitHub `401 Bad credentials`, the
failure occurs before model inference and therefore is not specific to gpt-5.6
or any request body. A refreshable persisted OAuth credential is rotated once automatically;
if its refresh token is missing, expired, or rejected, GitHub requires a new
interactive authorization. Check the account security log for
`oauth_access.destroy`; `explanation=max_for_app` means another login exceeded
GitHub's ten-token user/application/scope limit and evicted this credential. Then run:

```pwsh
copilot-bridge auth login
```

If GitHub auth succeeds but a gpt-5.6 id is absent from `/models`, check the
Copilot plan and organization model policy instead. Sol and Sol Fast require
Pro+/Max or an enabled Business/Enterprise policy; Terra requires a paid plan,
while current metadata also exposes Luna to Free and Edu accounts. Business and
Enterprise administrators must explicitly enable the new-model policy during rollout.

## Roadmap

| Milestone | Scope |
| --- | --- |
| ✅ M1 | Claude Code → Copilot Anthropic; identity adapters; full preprocessing pipeline |
| ✅ M2 | Cross-platform publish (win-x64, win-arm64, linux-x64, osx-arm64) |
| ✅ M3 | Codex (Responses shape) → `/codex/responses`; T1–T4 translators through the shared IR; command-auth `/codex/models` discovery with safe large-context limits; live `codex.exe` end-to-end |
| ✅ M4 | Gemini 4 Carbon, Hydrogen and Neon on native Gemini Developer API, Anthropic Messages and Codex Responses. Pi supports native Gemini and Chat Completions |

## References

- [`docs/pipeline-design.md`](docs/pipeline-design.md) — pipeline architecture spec
- [`docs/routing.md`](docs/routing.md) — `Routing.Locations` config reference
- [`docs/timeout-chain.md`](docs/timeout-chain.md) — timeouts along the Claude Code → bridge → Copilot chain
- [`docs/copilot-api-research.md`](docs/copilot-api-research.md) — Copilot API protocol notes
- [`docs/codex-implementation-design.md`](docs/codex-implementation-design.md) — Codex inference + model-metadata paths
- [`docs/token-storage.md`](docs/token-storage.md) — token-at-rest threat model
- [`docs/design.md`](docs/design.md) — original design doc
