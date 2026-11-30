## ADDED Requirements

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
