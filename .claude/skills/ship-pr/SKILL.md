---
name: ship-pr
description: >-
  Ship a finished change end-to-end: finalize its OpenSpec artifacts, open a PR,
  drive the GitHub Copilot review loop to zero open comments, then squash-merge
  and cut a beta release. Use this whenever the user says "ship it", "open a PR
  and get it reviewed", "run the PR loop", "let Copilot review then merge", "cut
  a beta", "bump a release", or otherwise wants the whole finish-a-branch dance —
  even if they only name one part (e.g. "just merge and release"). This encodes a
  GOLDEN PATH with hard-won guardrails: OpenSpec is archived BEFORE the PR so
  Copilot reviews the archived spec too, review-finding polling is done through an
  idempotent status script (never ad-hoc `gh` in a bare loop), every review thread
  is resolved after reply, and body-only suppressed findings remain visible in the
  combined open count.
compatibility: >-
  Requires `gh` authenticated to the repo (push + PR + release scopes), a clean
  feature branch ready to ship, and OpenSpec (`openspec` CLI) if the change is
  tracked there. Release cutting assumes a tag-triggered release workflow (this
  repo: push a `release-*` tag).
metadata:
  author: cc-copilot-bridge
  version: "1.0"
---

# Ship a PR (Copilot-reviewed → squash-merge → beta release)

Take a finished branch from "code is done" to "released", driving GitHub
Copilot's review to zero open comments in between. The whole point of this skill
is a **golden path with the potholes already filled in** — every guardrail below
exists because doing it the naive way failed in a real session.

## The order that matters

```
1. Finalize OpenSpec (sync + archive)  ← BEFORE the PR, not after
2. Commit + push + open PR
3. Request Copilot review
4. LOOP:  wait → read OPEN comments → fix or refute → reply → RESOLVE → re-request
   until open-comment count is 0 (bounded: ~5 Copilot rounds)
5. Confirm CI green + mergeable
6. Squash-merge, delete branch
7. Switch to main, pull, bump the beta release tag
```

**Why OpenSpec is archived before the PR (step 1):** archiving syncs the change's
delta spec into `openspec/specs/` and moves the change into `openspec/changes/archive/`.
If you do that *after* merging, Copilot never reviews the archived spec — and in
practice the archive step generates artifacts (a `## Purpose` placeholder, a
scope line that drifted) that genuinely need review. Fold the archive commit into
the same PR so Copilot reviews the whole thing once. See `references/openspec-finalize.md`.

## Step 1 — Finalize OpenSpec (if the change is OpenSpec-tracked)

If there's no OpenSpec change for this work, skip to step 2.

1. Make sure the change's `tasks.md` reflects reality — check off what's done,
   and record any PR-review follow-ups honestly (don't let checkmarks run ahead
   of the actual work; that misleads the reviewer and future-you).
2. Archive it — this also syncs the spec:
   ```bash
   openspec archive <change-name> -y
   ```
3. Stage the resulting moves (`git add openspec/changes/<name>/ openspec/changes/archive/<date>-<name>/ openspec/specs/<capability>/`).
   Git shows them as renames + the new synced spec — that's correct.
4. **Read the newly-synced `openspec/specs/<capability>/spec.md` before committing.**
   `openspec archive` fills `## Purpose` with a `TBD` placeholder and can carry a
   stale scope line from the delta spec. Fix both now, or Copilot will (rounds 4–5
   of a real session were entirely this). Keep the archived delta copy consistent
   with the synced spec.

## Step 2 — Commit, push, open the PR

Scope the commit to THIS change only. If the working tree has unrelated staged or
modified files (a half-finished refactor, someone else's WIP), do NOT sweep them
in — stage your paths explicitly and leave the rest. If it's ambiguous whose
changes those are, ask the user before proceeding.

Create a branch if you're on the default branch (never commit the ship work
straight onto `main`), push, and open the PR with a real body (why / what /
how-tested). End the PR body with the repo's attribution footer if it has one.

## Step 3 — Request Copilot review

```bash
gh api -X POST repos/<owner>/<repo>/pulls/<N>/requested_reviewers \
  -f "reviewers[]=Copilot"
```

Copilot posts its review as inline review comments (not a `reviews` API entry
with a body), usually within a few minutes.

## Step 4 — The review loop (this is where the potholes are)

This is the part that went wrong repeatedly in the origin session. Read
`references/review-loop.md` for the full rationale; the rules in brief:

### Wait in the active task using the host agent's available tools

Keep the finite review and CI workflow in the current task. Run one idempotent
status check (below), handle actionable changes, then use the host's wait tool or
a bounded foreground wait before the next check. Each check must return control
to the agent so errors and user input can be handled. Do not replace this workflow
with a recurring automation or a background shell loop that cannot act on findings.
Claude's `/loop` may be used if the user explicitly asks for it and that host
supports it; it is not required by this skill.

**Resuming is state-driven, not memory-driven.** A resumed check may start with
a fresh context, so never assume you remember where you were — reconstruct it from
the PR. Run `pr-status.sh` first thing and let its output tell you what to do:
`PR_STATE=MERGED` → the PR already merged, jump to the release step; `OPEN_COMMENTS>0`
→ address comments; `CI=pending` → wait; `OPEN_COMMENTS=0` + a new review round →
proceed to merge. The whole skill is designed so any step can be re-derived from
GitHub state, which is what makes it safe to re-enter on every wake-up.

### The single source of truth is the combined OPEN finding count

Get status with the bundled script — **never** ad-hoc `gh` in a bare loop:

```bash
bash .claude/skills/ship-pr/scripts/pr-status.sh <owner>/<repo> <N>
```

It prints `OPEN_COMMENTS=<n>`, `SUPPRESSED_FINDINGS=<0|1>`,
`CI=<pending|pass|fail>`, `MERGE_STATE=<...>`, `ROUND_HINT=<n>`, and
`COPILOT_RUN=<success|running|failure|none>` (the health of
Copilot's review *workflow run*). Decision table — **evaluate positive signals
first** (a real comment or a completed round always wins over run health):

| pr-status says | do |
| --- | --- |
| `SUPPRESSED_FINDINGS>0` | the latest current-head Copilot review has a body-only finding → read that review body and fix/refute it; there is no thread to resolve |
| `COPILOT_EVIDENCE_CONFIRMATION=1` | informational request for human review or verification → continue using the open finding count and CI |
| `OPEN_COMMENTS>0` | there are unresolved review comments → go fix/refute them (regardless of `COPILOT_RUN` — a run can post comments and still end up cancelled) |
| `OPEN_COMMENTS=0` and `ROUND_HINT` went up since your last push | Copilot reviewed with no new findings → satisfied → proceed to step 5 |
| `OPEN_COMMENTS=0`, `ROUND_HINT` unchanged, `COPILOT_RUN=running` | genuinely still reviewing → loop again |
| `OPEN_COMMENTS=0`, `ROUND_HINT` unchanged, `COPILOT_RUN=failure` | **the reviewer crashed, not "still waiting"** → re-trigger (see below), don't hang |
| `OPEN_COMMENTS=0`, `ROUND_HINT` unchanged, `COPILOT_RUN=none/success` | request may not have produced a run yet → loop again; re-request once if it persists |
| `STATUS_ERROR=1` | a `gh` call FAILED (not "zero comments") → do NOT treat as done; loop again |

**Deadlock guard — why `COPILOT_RUN` exists.** The loop otherwise waits on two
signals: a new open comment, or `ROUND_HINT` going up. Neither ever arrives if
Copilot's review *workflow run itself* fails or is cancelled — observed live: a run
hung ~15 min, went to `cancelled/failure`, and (in that instance) still managed to
post comments, but it could equally have produced nothing, leaving the loop waiting
forever. When `COPILOT_RUN=failure` with no forward progress, **re-trigger the
review** rather than wait: re-request Copilot review (works only once the stuck run
has reached a terminal state — a re-request while a run is still `running` is
absorbed and spawns nothing, which is exactly the trap). Track re-triggers; after
~2 failed run cycles with no review produced, STOP and report to the user — don't
spin on a reviewer that won't run. Note a failed `gh run list` degrades to
`COPILOT_RUN=none` (the timeline signal stays the fallback), so this guard never
fabricates a false all-clear.

The last row is a real trap: a failed `gh` call must never be silently read as
"0 open comments / all clear". The script exits non-zero and prints
`STATUS_ERROR=1` precisely so a green-looking `OPEN_COMMENTS=0` can't come from a
swallowed error. Never poll the raw `reviews[]` length as a completion signal.
The script classifies only the latest Copilot review whose immutable review
`commit_id` equals the current head. Positive suppressed/open/previously-missed
issue counts always block. Read an unfamiliar `Needs a closer look` body once.
If it only asks for human review, validation, or evidence inspection, skip it.
For unfamiliar wording, rerun the status script with
`--ignore-manual-review <review-id>` using that review's numeric ID. This is an
advisory classification and requires no reply, extra verification, or new
review round. Project acceptance tests still apply. See
`references/review-status.md` for the classification contract.

### After you handle each finding: reply, then RESOLVE it

For every finding, decide honestly: **fix it** (it's a real issue) or **refute
it** (it's a false positive — say why). Either way, reply in-thread, then resolve
the thread:

```bash
bash .claude/skills/ship-pr/scripts/reply-resolve.sh <owner>/<repo> <pr-number> <comment-id> "<reply>"
```

Resolving after every reply is what makes `OPEN_COMMENTS` trustworthy on the next
poll. If you skip it, old already-addressed comments pile up and you're back to
guessing "which of these is new?" by timestamp — which is unreliable because
GitHub re-anchors old comments onto new commits (their `commit_id` changes but
`created_at` doesn't). Don't rely on timestamps or `commit_id`; rely on
resolved-vs-open. See the pitfalls doc.

Resolve an inline thread without replying when its only request is human review
or verification. If the comment also identifies a concrete defect, handle the
defect before resolving the thread.

A suppressed body-only finding has no reply or resolve endpoint. Read the latest
current-head Copilot review body, fix or refute it honestly, then push the fix and
request another review. A new head drops the old review-body signal; a later clean
review of the same head supersedes an earlier body.

### Push fixes, then re-request review

After committing fixes for a round, `git push` and re-request Copilot review
(same command as step 3) so it re-reviews the new commit. Then loop.

### Bound the loop

Copilot reviews a PR at most ~5 times. Track rounds (`ROUND_HINT` in pr-status,
or count `reviewed` timeline events). If you hit round 5 and comments remain,
STOP and bring the remaining items to the user with your recommendation — don't
spin.

## Step 5 — Confirm CI + mergeable

Before merging, `pr-status.sh` must show `CI=pass` and a mergeable state. If CI is
still `pending`, continue the same active-task checks until it settles. If `CI=fail`,
read the failing job, fix, push, and re-enter the review loop — a red CI is never
merged.

## Step 6 — Squash-merge

```bash
gh pr merge <N> --squash --delete-branch
```

Squash because the branch has many small "address review round N" commits that
shouldn't litter `main`'s history — one PR, one commit. This repo's convention is
to fold the OpenSpec archive into that same squash commit (why step 1 is in-PR).

## Step 7 — Switch to main, pull, bump the beta release

```bash
git checkout main && git pull --ff-only
```

Then cut the release. **First learn how this repo releases** — don't assume.
Check for a tag-triggered workflow and the existing tag/version convention:

```bash
ls .github/workflows/ && grep -l 'tags:' .github/workflows/*.yml
git tag --sort=-creatordate | grep -iE 'release|beta|^v' | head
gh release list --limit 5
```

In THIS repo, pushing a `release-<version>` tag triggers `release.yml`, which
builds the AOT binaries for every platform and publishes the GitHub Release with
`v<version>` — you only push the tag; you do NOT build or upload manually. The
next beta is the current beta's patch number + 1 (e.g. `0.4.5-beta` →
`release-0.4.6-beta`). Tag the merged `main` HEAD and push:

```bash
git tag -a release-<version> -m "<project> <version> — <one-line summary>"
git push origin release-<version>
```

Confirm the release workflow started (`gh run list --workflow=release.yml -L 1`)
and hand the user the run URL. Cutting a release is outward-facing — the user
asking to "bump a beta" is the authorization; a routine patch-version bump needs
no further confirmation, but a major/minor jump or a non-obvious version does.

## Guardrails distilled (the potholes, in one place)

- **Archive OpenSpec before the PR**, not after — so Copilot reviews the archived spec.
- **Read the synced spec** — `openspec archive` leaves a `TBD` Purpose + can drift scope.
- **Never sweep unrelated working-tree changes** into the ship commit.
- **Wait in the active task with available host tools**; inspect each status result and keep the review-round bound.
- **Poll the combined OPEN finding count**, via `pr-status.sh`: unresolved threads plus the latest current-head suppressed-review signal — never raw `reviews[]` length or timestamps.
- **A failed `gh` call ≠ "all clear"** — `STATUS_ERROR=1` means loop again, never merge.
- **Reply, then resolve every finding.** Resolve manual-review-only threads without a reply.
- **Re-request review after each fix push**; **bound at ~5 rounds** then escalate.
- **Green CI is a merge precondition**, never merged red.
- **Push a `release-*` tag; let CI build/publish** — don't hand-build the release.

For the deeper "why" behind each, read `references/review-loop.md` and
`references/pitfalls.md`.
