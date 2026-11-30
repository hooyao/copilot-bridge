# Codex repository configuration

Codex reads the repository constitution from [`../AGENTS.md`](../AGENTS.md) and
discovers repo-owned workflows under [`../.agents/skills/`](../.agents/skills/).

Each package uses the Agent Skills standard: a directory with `SKILL.md` containing
YAML `name` and `description`, plus any referenced scripts and documents. This catalog
contains all eight local Claude workflows and five migrated `/opsx:*` command
templates. The workflows use the host agent's available tools rather than requiring
Claude-specific question, delegation, or scheduling APIs.

In Codex, invoke a workflow with `$copilot-model-sync`, `$real-client-verify`,
`$ship-pr`, or the corresponding `$openspec-*` skill. Natural-language requests can
also select a matching skill. Other agents implementing Agent Skills can read these
same packages; their automatic discovery directories depend on the host.

Claude Code supports the same skill format, but its current official project
discovery directory is still `.claude/skills`. Its newer `AGENTS.md` instruction
support does not establish `.agents/skills` discovery. Keep the three hand-maintained
Claude mirrors consistent with the standard copies. `CLAUDE.md` retains its one-line
import for older Claude versions and sessions needing that compatibility path.

Sources: [Agent Skills format](https://agentskills.io/specification),
[Claude skill locations](https://code.claude.com/docs/en/skills#where-skills-live),
and [Claude AGENTS.md support](https://code.claude.com/docs/en/memory#agents-md).

`config.toml` is intentionally ignored because it is machine-local and may
contain MCP endpoints, authentication headers, or other credentials. Keep those
values local; this repository requires no Codex MCP configuration to build,
test, or release.
