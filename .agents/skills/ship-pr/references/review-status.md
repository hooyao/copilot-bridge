# Review findings and manual verification

Skip comments whose only request is human review, verification, validation,
or evidence inspection. If the review also identifies a concrete problem,
address that problem. The project's own acceptance criteria still apply.

`pr-status.sh` recognizes several standard evidence-only overviews and prints
`COPILOT_EVIDENCE_CONFIRMATION=1` as an advisory signal. For unfamiliar wording,
read the latest current-head review once. When it contains only a manual review
reminder, classify that specific submission by its numeric GitHub review ID.

```bash
bash .agents/skills/ship-pr/scripts/pr-status.sh <owner>/<repo> <N> --ignore-manual-review <review-id>
```

The ID applies only while it identifies the latest Copilot review on the
current head. A new review gets classified independently.

- A positive `Suppressed comments (N)`, open-issue count, or previously-missed-issue
  count always produces a body finding.
- Resolve an inline reminder without a reply. All unresolved inline threads
  remain in the count until resolved.
- API failures report an error and block merging.

Run the status script's offline fixtures from the repository root.

```bash
bash .agents/skills/ship-pr/scripts/test-pr-status.sh
```

On a CRLF checkout, source the test script through `tr` in Bash.

```bash
bash -c 'source <(tr -d "\r" < "$1") "$2"' -- .agents/skills/ship-pr/scripts/test-pr-status.sh .agents/skills/ship-pr
```
