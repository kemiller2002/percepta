# Percepta

Percepta is the Echelon Foundry UI system repository.

This repository is bootstrapped with the Echelon engineering stack and is intended to consume shared Echelon UI/runtime packages rather than copy their implementation.

## Required Echelon stack

- **Praxis** — repository operating system and work protocol
- **Ordo** — State-Directed Engineering methodology and repository lifecycle
- **Aegis** — typed operational fault handling for .NET/F#
- **Forma** — zero-runtime Echelon web design system
- **Folio** — print/document component system
- **Limen** — browser boundary and lifecycle enforcement
- **Visual Engineering** — evidence-bounded UI research context
- **Communication Engineering** — evidence-bounded communication context

The repository bootstrap workflow installs, initializes, verifies, and pins the applicable capabilities. Runtime package versions are locked by npm/NuGet manifests after bootstrap.

## Bootstrap

The repository is designed to bootstrap itself in GitHub Actions. The bootstrap must:

1. install the native Echelon toolchain;
2. initialize Praxis and Ordo;
3. install the application-facing npm packages;
4. initialize Visual Engineering, Communication Engineering, and Limen;
5. restore the Aegis-enabled F# foundation project;
6. run strict verification for every repository capability;
7. commit generated manifests, lockfiles, and managed integration files.

Do not copy Forma, Folio, Limen, Aegis, or engineering-context source into this repository. Consume their versioned packages/lifecycle installers and preserve their ownership boundaries.



## Repository lifecycle

Percepta intentionally has two separate executable surfaces:

- `percepta` compiles and verifies semantic UI contracts and rendered evidence.
- `percepta-repo` installs and verifies the Percepta repository capability itself.

Do not use lifecycle health as semantic UI evidence, and do not make semantic verification commands own repository installation state.

The repository lifecycle owns only:

- `.echelon/percepta.json`; and
- the bounded `echelon:percepta` managed region inside `AGENTS.md`.

It does not own `.percepta/contracts/`, application code, browser binaries, semantic evidence, Praxis/Ordo state, or sibling Echelon managed regions.

From a source checkout:

```bash
npm run percepta-repo -- init
npm run percepta-repo -- status
npm run percepta-repo -- verify --strict
npm run percepta-repo -- doctor
npm run percepta-repo -- upgrade
```

The release distribution uses the tiny `@echelon-foundry/percepta-repository-lifecycle` launcher. The launcher contains no lifecycle policy: it downloads the self-contained binary matching its exact package version from the immutable `percepta-repo-v<version>` GitHub Release, verifies SHA-256, caches it, and forwards arguments and stdio.

See [Percepta Repository Lifecycle Distribution](docs/PERCEPTA-LIFECYCLE-DISTRIBUTION.md).

## What Percepta governs

Percepta defines and verifies what a user must be able to perceive about application state, available actions, constraints, and unresolved work.

It exists because an agent can build a UI that is accessible, responsive, visually coherent, and composed entirely from approved Forma components while still building the wrong product.

The core rule is:

> The agent may choose implementation details, but it may not silently redefine product meaning.

Percepta contracts cover:

- screen purpose and primary user question
- required semantic regions
- information hierarchy
- domain-state to UI-state projections
- legal and illegal action presentation
- required explanations for unavailable actions
- forbidden semantic UI patterns
- responsive obligations
- accessibility obligations
- verification evidence

## Architecture

```text
Ordo
  governs what is true and legal

Percepta
  governs what must be perceivable

Forma
  governs reusable presentation primitives

ROS / Praxis
  govern work, evidence, metrics, and completion
```

`src/Percepta.Core` contains the dependency-light semantic contract model.

`src/Percepta.Foundation` contains Echelon integrations such as Aegis and may later host adapters for Ordo, ROS, Praxis, Forma, and Limen.

See:

- [Project Charter](PROJECT-CHARTER.md)
- [Architecture](docs/ARCHITECTURE.md)
- [Contract Model](docs/CONTRACT-MODEL.md)
- [Verification Model](docs/VERIFICATION-MODEL.md)
- [Indy Init Investigation Workspace example](examples/indy-init-investigation-workspace.yaml)


## Contract compiler

Percepta.Core validates a typed `ScreenContract` and compiles valid contracts into deterministic agent implementation guidance plus a typed verification plan.

See [Contract Compiler](docs/COMPILER.md) and the typed [Indy Init example](examples/Percepta.Examples/IndyInit.fs).


## Executable verification

Percepta can verify a rendered application against a serialized semantic UI contract.

The executable stack is:

```text
.percepta/contracts/*.json
        ↓
Percepta.Core validation + compiler
        ↓
Percepta CLI
        ↓
Percepta.Adapter.Playwright
        ↓
rendered application + explicit state fixtures
        ↓
structural / state / interaction / accessibility / responsive evidence
        ↓
screenshots + optional visual review
        ↓
evidence.json
        ↓
completion gate
```

Install the matching Chromium once:

```bash
npm run percepta:install-browser
```

Check the environment and contracts:

```bash
npm run percepta:doctor
```

Compile all discoverable contracts:

```bash
npm run percepta:compile
```

Run the canonical Indy Init fixture:

```bash
npm run test:percepta:fixture
```

For an application-specific verification:

```bash
npm run percepta -- verify \
  --contract .percepta/contracts/my-screen.json \
  --url dist/my-screen.html \
  --fixture tests/percepta/my-screen-blocked.json
```

Required evidence fails closed. A required `Unavailable` result is not a pass and produces a non-zero exit code. Neither is a page that loads a file the commit does not hold, or a run that did not happen.

The first browser adapter uses Microsoft Playwright. Playwright remains outside `Percepta.Core`.

See [Executable Verification](docs/EXECUTABLE-VERIFICATION.md).

## License

Source available under PolyForm Noncommercial 1.0.0 for permitted noncommercial uses. Commercial use requires a separate license from Echelon Foundry. Previously distributed versions remain subject to the licenses under which they were released.

Commercial licensing information is forthcoming.
