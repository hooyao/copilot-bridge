## Why

The Claude skill packages already have copies under `.agents/skills`, but several instructions still require Claude-specific tool names, `/loop`, or an unavailable `claude-api` skill. Standard agents need to execute the same workflows using their own tools.

## What Changes

- Audit every local `.claude/skills` package and preserve its complete standard-directory counterpart.
- Make questions, progress tracking, spec synchronization, and review waits portable without changing protocol facts or release gates.
- Keep standard Agent Skills frontmatter valid and move lengthy prerequisites into the body.
- Retain Claude-compatible mirrors: current official Claude documentation supports `AGENTS.md` instructions but still lists `.claude/skills` for skill discovery.
- Document standard discovery and invocation without implying all agents search the same directory.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `agent-repository-compatibility`: Require portable skill instructions and valid standard metadata in the existing `.agents/skills` workflow catalog.

## Impact

Project skills, mirrored references, repository instruction documentation, and OpenSpec artifacts. No bridge runtime or client wire-protocol changes.
