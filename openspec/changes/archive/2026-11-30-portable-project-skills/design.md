## Context

There are eight local Claude skill packages: three repo-owned workflows and five generated OpenSpec workflows. All already have `.agents/skills` counterparts; five migrated `/opsx:*` command templates are also tracked there. Root-normalized repo-owned mirrors currently match, but their bodies contain dependencies on Claude-only scheduling and tool APIs. The real-client skill's compatibility frontmatter exceeds the Agent Skills 500-character compatibility limit.

## Goals / Non-Goals

**Goals:** Preserve all skill content and helpers, make host tool usage portable, and keep standard discovery metadata valid. Retain Claude discovery through its existing mirrors.

**Non-Goals:** Delete local Claude configuration/worktrees, change client protocol facts, run the release workflow, or require any specific scheduling or delegation API.

## Decisions

- Keep `.agents/skills` as the standard-agent catalog and `.claude/skills` as the current Claude discovery location. Maintain the three hand-maintained mirrors with root-only differences. Generated local Claude OpenSpec copies remain local as required by the existing ignore policy.
- Describe actions instead of requiring `AskUserQuestion`, `TodoWrite`, `Task`, or `Skill` tools by name. Questions can use the host's input tool or ordinary chat; spec sync runs directly from the named skill and finishes before archival.
- Wait for PR state in the active task with the host's available wait mechanism. Keep the deterministic status script, state reconstruction, failure handling, and review-round bound. `/loop` becomes an optional Claude-specific convenience rather than a prerequisite; never require a recurring automation to monitor a finite PR.
- Consult official Claude model documentation when a `claude-api` skill is unavailable, without weakening the live Copilot probe requirement.
- Move long real-client prerequisites out of frontmatter into the Markdown body; leave a concise compatibility summary within the standard limit.

## Risks / Trade-offs

- [Different agents discover different directories] → Document `.agents/skills` for standard agents and the official Claude `.claude/skills` location; do not claim universal auto-discovery.
- [Mirrors drift] → Run `AgentRepositoryCompatibilityTests` and check every local source package and its resources against the standard copy.
- [Removing host-specific APIs accidentally changes workflow gates] → Preserve protocol facts and review/verification gates; inspect only the portability edits and run existing script fixture checks.
