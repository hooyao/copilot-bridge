## Standard packages

Validated all 13 tracked `.agents/skills` entry points for parsed YAML, matching skill/directory names, standard fields, name/description/compatibility limits, and absence of required Claude-specific tool APIs. The bundled skill scaffold validator's remaining checks passed on isolated copies, with the standard `compatibility` field validated separately because its allowlist predates that field.

All eight local `.claude/skills` packages have complete standard-directory counterparts with identical file sets and bytes after replacing only the root path. The generated local Claude OpenSpec copies remain ignored; the three hand-maintained mirrors remain tracked.

## Existing regression checks

- `AgentRepositoryCompatibilityTests`: 4 passed, no failures.
- `ship-pr/scripts/test-pr-status.sh`: 40 offline status contracts passed, with no network or GitHub mutations.
- `openspec validate portable-project-skills --strict`: passed.
- `git diff --check`: passed.

## Claude discovery evidence

Consulted the current official documentation:

- [Skills](https://code.claude.com/docs/en/skills): the project discovery table uses `.claude/skills/<skill-name>/SKILL.md`; it does not document `.agents/skills` discovery.
- [Memory](https://code.claude.com/docs/en/memory#agents-md): native `AGENTS.md` project instructions are supported from v2.1.277, with availability caveats for some older sessions.

Instruction-file support and skill-directory discovery are separate capabilities. The conditional request to remove `.claude` is therefore not applied; its compatibility skill mirrors and local settings/worktrees remain intact.
