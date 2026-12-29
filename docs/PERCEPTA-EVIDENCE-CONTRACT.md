# Percepta evidence contract 1.1.0

Percepta writes `schemas/percepta-evidence.schema.json` with
`schemaVersion: "1.1.0"`. Semantic CLI releases `0.2.0` to `0.4.0` write
`1.0.0`. See [Compatibility](#compatibility).

Version 1.1.0 adds two things. Evidence lists
[every file the page loaded](#loaded-files). A run that did not happen
[says so in the result file](#runs-that-did-not-happen).

The envelope binds an experiment result to the files it actually read, its
effective contract configuration, the source checkout, the running Percepta
artifact, resolved runtime dependencies, and durable result artifacts.

## Loaded files

`loadedFiles` lists every file that the browser reports the page asked for:
documents, frames, scripts, modules, styles, fonts, images, media, fetched data,
worker scripts, files loaded by workers, and WebSocket connections. Percepta also
reads Chromium's own network log, so an address that the browser contacted without
reporting it is listed too. Files loaded late count, up to the moment the checks
end. Percepta then waits up to five seconds for requests that are still open.

| Property | Meaning |
| --- | --- |
| `origin` | `source` (in the repository), `outside-source` (a local file elsewhere), `remote`, or `unobserved` (something that can load code out of sight). |
| `location` | The path in the repository, the bare file name outside it, the remote scheme, host and port, or the kind of unobserved thing. |
| `resourceType` | The browser's name for the kind of request, such as `script` or `font`. `network` and `webtransport` come from the network log. |
| `outcome` | `loaded`, `failed`, `redirected` or `unfinished`. |
| `digest` | SHA-256 of the content. Absent when there was no content to hash. |
| `boundToSource` | `true` when the file is the one held by `sourceRevision`. |
| `reason` | Why a repository file is not bound, with the likely cause. Absent otherwise. |
| `gitConversion` | How the file matched when its bytes are not the committed bytes: `checkout` or `lfs`. Absent when they are the same. |

A run is complete only when every loaded file has `boundToSource: true`.

| Case | What Percepta does |
| --- | --- |
| The file differs from the commit, or is not committed | Records it with the digest of the content the browser got. The run is not complete. |
| The file changes during the run | Records both contents. The run is not complete. |
| Another origin, `localhost` included | Records it. No commit can vouch for it, so the run is not complete. |
| Redirect | Records each step. Only the last one has content. |
| Failed load of a file missing from the disk and the commit | Records it. The failure belongs to the commit, so it does not block. |
| Failed load of a file that is only in the commit, or only on the disk | Records it. The run is not complete. |
| Failed load of a remote file | Records it. The run is not complete, because another run could load it. |
| A local file whose request Chromium gives up before it reads anything: an SVG sprite in `<use>`, a `<track>`, a file in a sandboxed, `blob:` or `data:` frame, a file that the page's own security policy forbids, or a request that the page drops at once | Records it as `failed` with the digest on the disk. It does not block, unless the file differs from the commit. |
| A local file that Percepta did not answer for, and cannot show was unread | Records it without a digest. The run is not complete. |
| Request still open at the end | Records it as `unfinished`. The rules above decide whether it blocks. |
| `data:` and `blob:` URLs | Not listed. Their content comes from files that are listed. |
| A local file outside the repository | Records its name without its directory. The run is not complete. |
| A folder, or a name that is not UTF-8 | Records it. The run is not complete. |
| A shared worker, a worklet, or another kind of target that Percepta cannot watch | Records it as `unobserved`. The run is not complete, even if it loaded nothing. |
| A WebRTC connection made through the usual constructors | Records it as `unobserved`. The run is not complete. |
| A WebTransport connection | Records the address. The run is not complete. |

### The content that ran is the content that was hashed

Percepta reads a local file each time the page asks for it, hashes those bytes, writes
them to a private temporary folder and lets the browser open that copy. Content that has
been copied already is not copied again. A file that is swapped on the disk before,
during or after the load therefore cannot run under another file's digest. Percepta
reads the disk again at the end, so a file that changed during the run is refused.

Pages behave as they do when Chromium opens them from the disk. They see the address
they asked for, not that of the copy. What Chromium refuses for `file:` pages is still
refused, such as modules, and reading canvas pixels or stylesheet rules that come from
another file.

### What counts as the commit's file

A file counts when its content is one of these:

- the exact content in the commit;
- the content that Git checks out for it here, with line endings (`eol`,
  `core.autocrlf`), `ident`, encodings and other filters applied;
- the content named by a Git LFS pointer in the commit.

In the last two cases `gitConversion` says so, on the input and on the loaded file.
`verify` prints those files too. `validate-evidence` refuses evidence that leaves it out.

Committed links are followed inside the repository. A file in a submodule is compared
with the submodule commit that the repository names.

Percepta does not use `git hash-object --path`, because that ignores whatever stands
inside an `$Id: ... $` keyword, and code could hide there. It compares with the
checked-out form instead.

Not supported, and refused with the likely cause:

- a link that leaves the repository, or its submodule, or that is an absolute path;
- a link checked out as a text file (`core.symlinks=false`);
- a submodule that is not set up;
- a Git LFS pointer whose content was not pulled (run `git lfs pull`);
- line endings that differ from both the commit and what Git would check out here;
- a generated or uncommitted file.

Validate on a separate clean checkout, not in the folder where `verify` ran. Then a
local change or a local Git filter cannot vouch for itself. Copy the files listed in
`evidenceReferences`, such as screenshots, to the same paths there first. Percepta trusts the filters
in the local Git configuration, so this matters most for files with `gitConversion`.
Use the same line-ending settings there, because digests are of the files as checked out.
It ignores Git replacement objects.

Results and messages leave out the user name, password, query and fragment of an address,
because these can hold secrets. This also covers mistyped addresses, and addresses typed where a
path belongs. A message that lost something ends with
"(Parts of an address that can hold secrets were left out.)".

What stays of an address depends on the place:

| Place | What stays |
| --- | --- |
| `loadedFiles` | Scheme, host and port of a remote address. The path of a local file. |
| Messages and reasons | Scheme, host and port of a remote address. The path of a local one. |
| `evidenceReferences` of an external semantic review | The path too. The review file itself is not changed. |
| `repository` | The path too, because it names the repository. |
| `baseUrl` and `url` of [`verify-app`](SCREEN-BINDING.md#running) | The path too. |

**Not recognised as secrets:**

- A secret inside the path of an address, such as `https://host/reset/SECRET`. This includes a
  password that is typed with a `/` after digits, as in `http://user:12/34@host`.
- Text that is no address, such as `token=SECRET` in an error of the page. Only the secrets of
  addresses on the command line are also removed from such text. Those shorter than 8 characters
  (passwords: 4) are removed only from addresses. The queries in committed bindings are not removed.
- Text without `//` that names another host, such as `user:SECRET@other` in an error of the page.
- The name of a file or folder that you choose, such as `--out "a.json?token=SECRET"`.

`repository` holds the Git remote only when its shape is known:

- `http(s)`, `ssh` and `git` addresses, `git@host:path`, `[git@host:2222]:path` and
  `codecommit::region://name`;
- local paths: `/path`, `./path`, `../path`, `~/path`, a bare relative path, a drive letter,
  `\\server\share`, `file:///path` and `file://server/share`.

It never holds a password or query. The user name of an `ssh` address or of `name@host:path` stays,
because it can decide which repository is meant and is no secret. The user name of a web address and
the profile name of `codecommit` are left out.

Any other remote is recorded as a fixed text. `verify` can still pass then, but its evidence names no
repository and never validates. `verify` says so in a `NOTE:`. Set the remote to a usual address with
`git remote set-url origin <address>` and run `verify` again. Keep passwords and tokens in a Git
credential helper, not in the address. Evidence of earlier versions stays valid when its remote
has a known shape, also when it holds a password or token.

- `--out`, `--screenshots` and `--baselines` refuse an address (`scheme://`), because it would become a file name.
- Percepta does not change earlier results. Those of earlier versions can still hold secrets.

Limits:

- A remote digest covers the content as the browser reports it. For text that is
  the decoded text, so it can differ from the digest of the original bytes.
- WebRTC is noticed by a script that Percepta puts in every frame, not by the browser.
  It covers the usual ways to make a connection. A page written to avoid it might succeed.
- During a run the network log, with whole addresses, and the copies of the page's files
  stand in a private temporary folder. It is deleted at the end, on Ctrl-C and
  `SIGTERM`, and when its terminal closes. A run that is killed in another way can leave it behind.
- The temporary folder needs room for one copy of each file that the page loads. If it is
  missing, full or not writable, the run stops with exit code 3 and says so. Set `TMPDIR`
  (`TEMP` on Windows) to use another folder.
- `file:` pages cannot load modules, workers or fetched data from other local
  files. Chromium refuses. A refused module is recorded as `failed`.

## Runs that did not happen

`verify` replaces the result file before it starts. If the run cannot start,
stops early or is killed, the file says so:

```json
{
  "outcome": "did-not-run",
  "complete": false,
  "reason": "The browser checks could not start or finish: ...",
  "supersededEvidence": {
    "file": "screen.evidence.superseded-0123456789ab.json",
    "digest": "...",
    "digestAlgorithm": "sha-256"
  },
  "schemaVersion": "1.1.0",
  "results": []
}
```

This is not evidence, and it has no evidence digest. `validate-evidence` answers
`INVALID` with `PERCEPTA.EVIDENCE.DID_NOT_RUN`. `status` prints `DID NOT RUN`.

The earlier result is never deleted or changed. Every run first renames it to
`<name>.superseded-<start of its digest>.json` in the same folder. `status` does
not list these files. Delete them when you no longer need them. If the earlier result
cannot be renamed, nothing runs. The command exits `2` and says that the result
standing there is not from this run.

Only one run at a time can write a result file. A second one on the same machine stops
with exit `2` and changes nothing. Where that lock does not work, such as on a folder
shared between machines, the run id decides: a run whose place was taken by a newer
run does not write its result, says so and exits `3`.

If the contract cannot be read, Percepta looks for the result that names that
contract. If there is none and no `--out`, it writes
`.percepta/evidence/last-attempt.json` instead. `status` then says first that the last
attempt could not be tied to a contract. The next `verify` that can be tied removes the
note.

`status` also marks evidence for a commit other than the current one as `STALE`.

## Identity and hashing

All digests use SHA-256 and lowercase hexadecimal. File digests cover the raw
file bytes read from disk. Percepta calculates these values; `verify` does not
accept caller-supplied hashes.

Percepta canonical JSON is UTF-8 JSON written with no insignificant whitespace,
the property order shown below, standard `System.Text.Json` escaping, and these
collection rules:

- inputs sort by `(role, path)`;
- loaded files sort by `(location, resourceType, outcome, digest)`;
- dependencies sort case-insensitively by `(dependencyName, dependencyVersion)`;
- evidence references sort by `(kind, path)`;
- evaluation results retain the screen contract's declared order.

`inputDigest` hashes the canonical array of complete input identity objects:
`role`, `path`, `digest`, `digestAlgorithm` and, when present, `gitConversion`. Inputs include the normalized
screen contract, local rendered target, state fixtures, supplied semantic
review, and any visual baselines that existed before execution. A run with
`--update-baselines` replaces baselines without comparing them, so it lists none.

Source-controlled inputs (`contract`, `target`, `fixture`, and
`semantic-review`) must also match the Git blob at `sourceRevision`. A visual
baseline may be created by an earlier run in the same controlled workspace; it
is bound by its recorded content digest but is not required to exist in the Git
tree.

`configurationDigest` hashes this canonical object in order:
`contractReference`, `contractSha256`, `updateBaselines`. `contractSha256`
hashes Percepta's normalized contract serialization, rather than arbitrary
source JSON whitespace.

`evidenceDigest` hashes the canonical stable projection in this order:

1. `schemaVersion`, `experimentId`;
2. `repository`, `sourceRevision`;
3. aggregate input fields, sorted `inputs` and, from 1.1.0, sorted `loadedFiles`;
4. aggregate configuration fields and `configuration`;
5. `artifact`, sorted `dependencies`;
6. `outcome`, `evaluationResults`, sorted `evidenceReferences`;
7. `screen`.

The stable projection excludes `runId`, `createdAt`, `evidenceDigest` itself,
and the legacy compatibility projection. File references in evaluation results
are stored relative to the source root, so temporary checkout locations do not
enter the stable projection. Therefore two executions with unchanged stable
content have the same `evidenceDigest`. The digest establishes integrity, not
producer authenticity.

## Runtime-derived provenance

`verify` derives the source repository and revision from the enclosing Git
checkout. It hashes local input files and the running `Percepta.Cli.dll`, and
reads resolved package versions from the running artifact's `.deps.json`.
Required identities that cannot be established are errors; Percepta does not
emit empty or guessed values.

The contract requires a local target file. An HTTP(S) target is rejected
because the CLI cannot independently bind it to source bytes with the current
adapter.

Every release archive contains `percepta-artifact.json`. Its artifact and
dependency identities are generated during packaging. Its own format is still
`schemaVersion: "1.0.0"`. Treat that file as
trusted only after verifying the containing release archive against GitHub
release checksums and build-provenance attestation.

## Independent validation

```sh
percepta validate-evidence \
  --evidence evidence.json \
  --source-root /trusted/source/checkout \
  --trusted-artifact-metadata /verified/release/percepta-artifact.json \
  --out validation.json
```

The validator recomputes inputs, loaded files, normalized configuration, evidence artifacts,
and the stable evidence digest. It compares Git source identity and release
artifact/dependency identities with the supplied trusted boundaries.

| Result | Exit | Meaning |
| --- | ---: | --- |
| `VALID` | 0 | Every required check passed. |
| `INVALID` | 3 | Evidence is missing, malformed, altered, or mismatched. |
| `UNVERIFIABLE` | 4 | A trusted source or release-artifact boundary is unavailable, or the page loaded a remote file or something unobserved. |

Both `INVALID` and `UNVERIFIABLE` prevent acceptance. `outcome:
"not-satisfied"` is permitted in valid evidence; evidence integrity and
experimental success are separate claims.

`VALID` evidence 1.1.0 means that every loaded file is the commit's. A local file
that is not makes the evidence `INVALID`.

## Compatibility

**1.0.0 evidence in a 1.1.0 command.** It is read and validated as before, and
keeps its digest. It does not list loaded files, so `validate-evidence` prints a
note that they were not checked. The validation JSON holds the
same note in `notes`. The JSON Schema accepts both versions.

**1.1.0 evidence in a 1.0.0 consumer.**

| Consumer | What it sees |
| --- | --- |
| `validate-evidence` in releases `0.2.0` to `0.4.0` | `INVALID`, exit 3: `Unsupported evidence schemaVersion '1.1.0'` |
| The 1.0.0 JSON Schema | Not valid: `schemaVersion` and `loadedFiles` are refused |
| `status` in those releases | Works. A run that did not happen shows `complete=false` |
| A script that reads `complete` and `results` | Works. `complete` can be `false` while every entry in `results` passed: read `loadedFiles` |

So an older validator never accepts 1.1.0 evidence. Upgrade the validator before
the producer.

The envelope retains `screen`, `contractSha256`, `generatedAtUtc`, `complete`,
and `results` as a compatibility projection for the 0.1.x status and evidence
reference consumers. Independent validation rejects conflicts between those
properties and `createdAt`, `outcome`, `evaluationResults`, or configuration.

Praxis can continue storing the JSON path as work evidence. Dokimos can bind
that artifact digest to an attestation. Ordo references remain ordinary durable
evidence paths. This contract does not claim those consumers understand the new
fields, and it changes none of their contracts.
