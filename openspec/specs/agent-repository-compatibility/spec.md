# agent-repository-compatibility Specification

## Purpose
Define how one canonical repository constitution, parity-checked project skills,
and secret-safe local configuration provide equivalent Claude Code and Codex
agent workflows after a fresh clone.
## Requirements
### Requirement: Repository instructions have one canonical source
The repository SHALL provide `AGENTS.md` as the canonical cross-agent
constitution, and Claude Code SHALL consume that same content through
`CLAUDE.md` without maintaining a duplicated instruction body.

#### Scenario: Codex opens a fresh clone
- **WHEN** Codex enters the repository
- **THEN** it discovers the complete project guidance from the tracked root `AGENTS.md`

#### Scenario: Claude Code opens a fresh clone
- **WHEN** Claude Code reads the tracked root `CLAUDE.md`
- **THEN** that file imports `AGENTS.md` as the single instruction source

### Requirement: Codex discovers the project workflows
The repository SHALL track Codex-compatible skill packages under
`.agents/skills` for model synchronization, real-client verification, PR
shipping, and OpenSpec workflows required by `AGENTS.md`.

#### Scenario: Codex is asked to ship a PR
- **WHEN** the operator invokes the repository ship workflow in a fresh clone
- **THEN** Codex can discover `ship-pr` and every referenced script and document under `.agents/skills/ship-pr`

#### Scenario: Codex verifies a real client
- **WHEN** `AGENTS.md` requires the `real-client-verify` workflow
- **THEN** Codex can discover the skill, its evidence references, and its SQLite reader under `.agents/skills/real-client-verify`

#### Scenario: Codex applies an OpenSpec change
- **WHEN** the operator invokes an `/opsx:*` workflow
- **THEN** the corresponding tracked OpenSpec skill is available under `.agents/skills`

#### Scenario: Ship review contains more than one page of threads
- **WHEN** the ship workflow evaluates a pull request with more than 100 review threads
- **THEN** its primary safety check paginates every thread page and counts every unresolved thread before permitting merge

#### Scenario: An unresolved comment is on a later thread page
- **WHEN** the workflow replies to and resolves a comment outside the first 100 review threads
- **THEN** thread lookup paginates all pages and locates the owning thread instead of leaving the known comment unresolved

### Requirement: Ship review separates findings from evidence confirmation
The ship status check SHALL keep positive suppressed, open, and previously-missed
issue counts blocking, regardless of a clean overview headline. It SHALL report
only the recognized evidence-only closer-look overview as a separate
`COPILOT_EVIDENCE_CONFIRMATION` signal. Unknown closer-look bodies, additional
unclassified text, unresolved inline threads, and API failures MUST NOT become an
all-clear. Shipping still requires inspecting actual real-client execution evidence.

#### Scenario: Clean overview requests client-evidence confirmation
- **WHEN** the latest current-head Copilot review consists only of the known evidence-confirmation overview and `No open issues`
- **THEN** the status reports zero body findings and a positive evidence-confirmation signal
- **AND** the operator still verifies the actual client-owned execution evidence before merging

#### Scenario: Clean headline accompanies a body finding
- **WHEN** a review contains a positive suppressed or previously-missed issue count beside `No open issues`
- **THEN** the body finding remains blocking

#### Scenario: Closer-look wording is not recognized
- **WHEN** a closer-look review has an unknown concern or extra unclassified text
- **THEN** the status retains a blocking body finding rather than infer that the review is clean

### Requirement: Mirrored project skills retain semantic parity
Every hand-maintained project skill mirrored between `.claude/skills` and
`.agents/skills` SHALL have the same file set and content after normalizing only
the skill-root path. Agent compatibility MUST NOT change protocol facts, model
ids, verification gates, or task semantics.

#### Scenario: A mirrored skill is edited on one side
- **WHEN** CI compares the Claude and Codex copies after root-path normalization
- **THEN** any missing file or semantic content difference fails the contract

#### Scenario: A skill contains a self-reference
- **WHEN** a command in a Codex skill invokes one of its bundled scripts
- **THEN** the command resolves through `.agents/skills` rather than `.claude/skills`

### Requirement: Local Codex credentials never enter version control
The repository SHALL ignore `.codex/config.toml` and SHALL keep tracked Codex
documentation free of API keys, authentication headers, and other machine-local
credentials.

#### Scenario: A developer configures a local MCP server
- **WHEN** credentials are written to `.codex/config.toml`
- **THEN** Git ignores that file while continuing to track credential-free repository documentation under `.codex`

#### Scenario: Codex compatibility is reviewed for shipping
- **WHEN** the compatibility files are staged
- **THEN** no local `.codex/config.toml` or credential value is present in the staged diff

### Requirement: Project skills execute through available agent tools

The standard skill catalog SHALL preserve all eight existing local Claude workflows and their required resources. Entry points SHALL have valid Agent Skills frontmatter with matching names, meaningful descriptions, and compatibility metadata within the standard size limit. Workflows SHALL describe required actions without requiring another agent's unavailable question, progress, delegation, skill-invocation, or scheduling API. Existing protocol facts, verification gates, and release preconditions SHALL remain intact.

#### Scenario: A standard agent asks for an OpenSpec change selection
- **WHEN** the agent lacks Claude's AskUserQuestion tool
- **THEN** it asks through its available user-input tool or ordinary chat without blocking on a nonexistent API.

#### Scenario: A standard agent syncs before archive
- **WHEN** the archive workflow requires spec synchronization
- **THEN** the agent applies the sync instructions directly and verifies completion before archiving, without requiring Claude's Task or Skill tools.

#### Scenario: A standard agent waits for a PR review
- **WHEN** the agent lacks Claude's loop or ScheduleWakeup mechanism
- **THEN** it waits within the active task, rechecks the bundled status script, and keeps the bounded review and CI gates.

#### Scenario: Claude discovers repository skills
- **WHEN** Claude uses the officially documented project skill discovery path
- **THEN** `.claude/skills` retains its compatible mirrors while `.agents/skills` provides the standard-agent copies.

#### Scenario: Compatibility metadata is lengthy
- **WHEN** a skill requires detailed platform and credential prerequisites
- **THEN** those details remain in its Markdown body and the compatibility summary stays within 500 characters.
