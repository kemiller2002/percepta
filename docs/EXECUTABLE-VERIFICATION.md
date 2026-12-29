# Executable Verification

Percepta can now move from a typed UI contract to evidence against a rendered application.

## Repository convention

Serialized contracts live under:

```text
.percepta/
  contracts/
    <screen>.json
  baselines/
    <screen>/
  evidence/
```

The canonical Indy Init contract is:

```text
.percepta/contracts/indy-init-investigation-workspace.json
```

## CLI

Outside this repository, use the released `percepta` archive (tags `percepta-semantic-v*`). It needs no .NET installation. See [PERCEPTA-SEMANTIC-CLI.md](PERCEPTA-SEMANTIC-CLI.md). The `dotnet run` commands below are source builds for developing Percepta. Their output is not released evidence.

From the repository root:

```bash
dotnet run --project src/Percepta.Cli/Percepta.Cli.fsproj -- compile
dotnet run --project src/Percepta.Cli/Percepta.Cli.fsproj -- doctor
dotnet run --project src/Percepta.Cli/Percepta.Cli.fsproj -- status
```

Install the Playwright-matched Chromium once per environment:

```bash
dotnet run --project src/Percepta.Cli/Percepta.Cli.fsproj -- install-browser
```

Verify a rendered page:

```bash
dotnet run --project src/Percepta.Cli/Percepta.Cli.fsproj -- verify \
  --contract .percepta/contracts/indy-init-investigation-workspace.json \
  --url tests/fixtures/indy-init/index.html \
  --fixture tests/fixtures/indy-init/blocked.json \
  --fixture tests/fixtures/indy-init/legal.json
```

## Applications with many screens

A served application with its own screen ids and routes is verified with `percepta verify-app` and an application-owned screen binding. See [SCREEN-BINDING.md](SCREEN-BINDING.md) for the binding file, the screen-identity attribute, the state-injection contract and the `PASS` / `FAIL` / `NOT-BOUND` / `NOT-APPLICABLE` verdicts.

## Semantic hooks

Percepta's browser adapter recognizes semantic evidence hooks.

```html
<section data-percepta-region="hypotheses">
  ...
</section>

<p data-percepta-observation="blocker-visible">
  Blocking unknown: delivery photo has not been reviewed.
</p>

<button data-percepta-capability="confirm-root-cause" disabled>
  Confirm root cause
</button>

<p data-percepta-unavailable-reason-for="confirm-root-cause">
  Review the delivery photo first.
</p>

<a data-percepta-blocker-link-for="confirm-root-cause" href="#unknowns">
  Go to blocker
</a>
```

These attributes are verification hooks. They do not make the associated statement true.

The application's domain model remains authoritative.

## State fixtures

A testable application may expose:

```javascript
window.__perceptaSetState = async state => {
  // Ask the application to project this explicit test state.
  // Percepta awaits a returned promise.
};
```

A fixture contains active domain predicates and known capability legality:

```json
{
  "name": "blocked-investigation",
  "predicates": [
    "blocking-unknown-exists"
  ],
  "capabilities": {
    "confirm-root-cause": "illegal"
  }
}
```

A region whose contract visibility is `when` a predicate must be visible in every fixture that activates that predicate. This is state-projection evidence.

Every supplied fixture is checked against every obligation it activates, not only the first match. State-projection and interaction evidence cite only the fixtures that were exercised.

If a declared projection or a conditional region has no fixture coverage, state-projection evidence is `Unavailable`, not `Passed`.

## What counts as visible

Required regions, observations, unavailable explanations and blocker links must be rendered: not `hidden`, not `display: none`, not `visibility: hidden`, and not empty in size. Neither the element nor an ancestor may have `opacity: 0`. A transparent element gets up to two seconds to become visible, so one that fades in passes.

Capability controls must be rendered, but their opacity is not checked, because a styled control may sit over a transparent native input.

These cases are not detected: text that is off-screen, clipped or the same colour as its background, transparent text inside an opaque hooked element, and an element that is nearly transparent, transparent through a filter or mask, or covered by another element.

## Evidence

Verification writes a JSON evidence report containing each declared obligation.

Required evidence gates completion. So do the files the page loads: each must be
the one held by the commit. A run that cannot start or finish replaces the old
result with one that says so. See
[PERCEPTA-EVIDENCE-CONTRACT.md](PERCEPTA-EVIDENCE-CONTRACT.md).

```text
Passed              acceptable
NotApplicable       acceptable with reason
AcceptedDeviation   acceptable with explicit reason
Failed              blocks completion when required
Unavailable         blocks completion when required
```

Supporting evidence can remain unavailable without making required evidence appear complete.

## Responsive evidence

Each contract declares concrete CSS-pixel viewports and semantic regions that must remain visible.

The Playwright adapter:

- sets the exact viewport;
- reapplies the selected state fixture;
- checks required regions;
- checks required responsive observations;
- detects horizontal document overflow;
- captures a screenshot.

## Visual regression

The initial visual-regression adapter uses exact screenshot baselines.

Use `--update-baselines` to establish them intentionally.

Exact screenshot comparison is deliberately supporting evidence by default because browser rendering can be more brittle than semantic checks.

## Semantic visual review

A human or vision-capable reviewer can provide an external evidence document:

```json
{
  "status": "Passed",
  "summary": "Blocking state is visually prominent.",
  "evidenceReferences": [
    "review:123"
  ]
}
```

Supply it with `--semantic-review`.

External visual review cannot override deterministic failures.

## Completion gate

The CLI exits non-zero when required evidence is missing, unavailable, or failed,
when a loaded file is not the commit's, and when the run did not happen.

The adversarial experiment (`tests/Percepta.Adversarial.Tests`) is a gate too. It
exits `3` when it misses a fault, `2` when the unchanged page does not pass, and
`10` when it breaks. It writes its results in every case, and workflows upload them.

This allows ROS, CI, and other governing systems to use Percepta verification as a completion gate without giving Percepta authority over the underlying domain state.
