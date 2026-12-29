---
id: DF-PERCEPTA-2026-0005
title: Record every file a page loads, and never leave an old pass as the result of a run that did not happen
status: accepted
type: decision-record
decision_type: engineering
research_area: percepta-evidence
created: 2026-12-28
updated: 2026-12-28
confidence: high
supporting_evidence:
  - tests/Percepta.Evidence.Tests
related_documents:
  - research/decisions/DF-PERCEPTA-2026-0004--version-evidence-contract.md
  - docs/PERCEPTA-EVIDENCE-CONTRACT.md
  - schemas/percepta-evidence.schema.json
supersedes: []
superseded_by: []
tags:
  - percepta
  - evidence
  - reproducibility
derived_from: []
provenance:
  contributions:
    EXE-20261229T021350509Z-a7859d07:
      operations: [created]
      at: 2026-12-29T02:13:50Z
      actor:
        kind: agent
        id: anthropic/claude-code
        provider: anthropic
        model: unknown
        runtime: claude-code
      reason: "Record every loaded file and never leave a stale pass"
---

# DF-PERCEPTA-2026-0005

## Context

A review on 2026-12-28 showed three gaps. Evidence contract 1.0.0 hashed the page
but not the scripts it loads, so evidence could be `VALID` for code that was never
tested. A run that could not start left an older pass in place. The adversarial
experiment exited 0 when it missed faults.

## Decision

On 2026-12-28 the owner told the agent to go ahead with its recommendations, which
included these three changes. They become evidence contract `1.1.0`:

1. Evidence records every file the page loads, with a digest.
2. A run that cannot start or stops early never leaves an old pass in place.
3. The experiment command exits non-zero when it finds failures or cannot run.
   Results are still written and uploaded.

The agent that built it made these choices. The owner has not decided them one by one:

4. A run is complete only when every loaded file is the one held by the commit.
   A remote file therefore blocks completion, as an HTTP(S) target already does.
5. Remote files are named by scheme, host and port only, because paths and queries
   can hold secrets.
6. The earlier result is renamed, never deleted, on every run.
7. The experiment fails on any missed fault. The 90% threshold still decides only
   whether the hypothesis is supported.
8. Contract 1.0.0 evidence stays readable and can still be `VALID`.
9. The browser opens private copies of bytes that Percepta has hashed, so a file
   swapped on the disk cannot run under another file's digest.
10. Whatever can load code out of sight blocks completion: shared workers, worklets
    and WebRTC. Chromium's network log shows anything else the browser contacted.
11. A file is the commit's when it equals the committed content, the content Git
    checks out for it, or the content its Git LFS pointer names. Evidence says when it
    was one of the last two.
12. One run at a time writes a result file, and an older run never replaces a newer
    result.

## Alternatives considered

- **Allow remote files and only record them.** Rejected: the evidence would claim
  a commit that does not hold the code that ran.
- **Compare with `git hash-object --path`.** Rejected: it ignores the text inside an
  `$Id$` keyword, so foreign code could hide there.
- **Only hash the disk before and after.** Rejected: a file swapped and restored in
  between would not be noticed.
- **Delete the old result.** Rejected: evidence must not be destroyed silently.
- **Allow an empty `Unavailable` report.** Rejected: it would look like evidence.

## Consequences

- Pages that use a font or script from another site no longer complete until the
  file is copied into the repository.
- Validators in releases `0.2.0` to `0.4.0` refuse 1.1.0 evidence.
- Pages that use a shared worker, a worklet or WebRTC cannot complete.
- Renamed results collect beside new ones until someone deletes them.
- The next semantic CLI release needs a new version. This change does not set it.

## Reversibility

Later behaviour can change in a new contract version. Published 1.0.0 evidence is
unaffected.
