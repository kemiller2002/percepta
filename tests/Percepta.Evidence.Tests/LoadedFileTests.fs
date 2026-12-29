/// Evidence contract 1.1.0: every file the page loads is recorded and compared with the commit.
module Percepta.Evidence.Tests.LoadedFileTests

open System.Text.Json.Nodes
open Percepta.Evidence.Tests.Workspace

let private withHead added = page |> insertBefore "</head>" added
let private withBody added = page |> insertBefore "</body>" added

let private everyKind area =
    let app =
        create area "every-kind" [
            "index.html",
            withHead """<link rel="stylesheet" href="app.css?theme=TOKEN-LOCAL"><script src="app.js"></script><script type="module" src="module.js"></script>"""
            |> insertBefore "</main>" """<img alt="" src="picture.svg"><img alt="" src="nowhere.png"><img alt="" src="data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg'/>"><p class="lettering">Text</p>"""
            |> insertBefore "</body>" """<iframe title="frame" src="frame.html"></iframe><script>
              new Worker(URL.createObjectURL(new Blob(['1'])));
              addEventListener('load', () => setTimeout(() => {
                const late = document.createElement('script'); late.src = 'late.js'; document.body.append(late);
              }, 200));</script>"""
            "app.css", "@import 'more.css'; @font-face { font-family: Lettering; src: url(lettering.woff2); }"
            "more.css", ".lettering { font-family: Lettering, sans-serif; }"
            "lettering.woff2", "not a real font"
            "app.js", "window.app = 1;"
            "module.js", "window.module = 1;"
            "picture.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>"
            "frame.html", "<!doctype html><script src='framed.js'></script>"
            "framed.js", "window.framed = 1;"
            "late.js", "window.late = 1;"
        ]

    let run = verify app
    let recorded = loadedFiles app |> List.map (text "location")
    let everyRecord = loadedFiles app |> List.map _.ToJsonString() |> String.concat "\n"

    let expected =
        [ "index.html"; "app.css"; "more.css"; "lettering.woff2"; "app.js"; "module.js"; "picture.svg"; "frame.html"; "framed.js"; "late.js" ]

    let validation = validate app
    let digest = text "evidenceDigest" (report app)
    let rerun = verify app

    [
        check "a committed page that loads many files is complete" (run.Exit = 0) run.Output
        check "evidence is written as contract 1.1.0" (text "schemaVersion" (report app) = "1.1.0") (text "schemaVersion" (report app))
        check
            "scripts, modules, styles, imports, fonts, images, frames and late files are recorded with their digest"
            (expected
             |> List.forall (fun name ->
                 loadedAt name app
                 |> List.exists (fun file -> text "digest" file = sha256Of app name && text "boundToSource" file = "true")))
            everyRecord
        check
            "a file missing from both the disk and the commit is recorded as failed and does not block"
            (loadedAt "nowhere.png" app |> List.exists (fun file -> text "outcome" file = "failed" && isNull file["digest"]))
            everyRecord
        check
            "data: and blob: content is not listed as a file"
            (recorded.Length > 0 && recorded |> List.forall (fun location -> not (location.StartsWith "data:" || location.StartsWith "blob:")))
            everyRecord
        check
            "a query string is never written to the evidence"
            (recorded.Length > 0 && not ((read app defaultResult).Contains "TOKEN-LOCAL"))
            everyRecord
        check "the evidence is VALID" (validation.Exit = 0) validation.Output
        check
            "an unchanged rerun has the same evidence digest"
            (rerun.Exit = 0 && digest <> "" && text "evidenceDigest" (report app) = digest)
            (digest + " then " + text "evidenceDigest" (report app))
    ]

let private changedScript area =
    let app = create area "changed-script" [ "index.html", withHead """<script src="app.js"></script>"""; "app.js", "window.app = 'committed';" ]
    write app "app.js" "window.app = 'not committed';"
    let run = verify app
    let record = loadedAt "app.js" app
    let recordedDigest = sha256Of app "app.js"
    write app "app.js" "window.app = 'committed';"
    let validation = validate app

    [
        check "NEGATIVE CONTROL: a script that differs from the commit stops the run being complete" (run.Exit = 3) run.Output
        check "the differing script is named to the person" (run.Output.Contains "app.js") run.Output
        check
            "the differing script is recorded as it was loaded"
            (record |> List.exists (fun file -> text "digest" file = recordedDigest && text "boundToSource" file = "false"))
            (read app defaultResult)
        check
            "NEGATIVE CONTROL: restoring the script afterwards does not make the evidence VALID"
            (validation.Exit = 3)
            validation.Output
    ]

/// The page holds the first state for a while, so the script can change after it was loaded.
let private changedDuringRun area =
    let app =
        create area "changed-during-run" [
            "index.html",
            withHead """<script src="app.js"></script>"""
            |> insertBefore "</body>" (holding 1500)
            "app.js", "window.app = 'committed';"
        ]

    let child, scriptWasRead = startWatched area app
    scriptWasRead ()
    write app "app.js" "window.app = 'rebuilt';"
    child.WaitForExit()

    [
        check
            "NEGATIVE CONTROL: a script that changes during the run stops the run being complete"
            (child.ExitCode = 3 && loadedAt "app.js" app |> List.exists (fun file -> text "boundToSource" file = "false"))
            (read app defaultResult)
    ]

/// Chromium refuses these on `file:` before it reads anything, so the committed page behaves the same everywhere.
let private refusedByBrowser area =
    [
        "sprite", "shapes.svg", "<svg xmlns='http://www.w3.org/2000/svg'><symbol id='a'/></svg>", """<svg aria-hidden="true"><use href="shapes.svg#a"/></svg>"""
        "track", "words.vtt", "WEBVTT\n", """<video aria-hidden="true"><track default src="words.vtt"></video>"""
    ]
    |> List.collect (fun (name, file, content, markup) ->
        let app = create area name [ "index.html", withBody markup; file, content ]
        let run = verify app
        let recorded = loadedAt file app |> List.map (text "outcome")
        let validation = validate app
        write app file (content + " ")
        let changed = verify app

        [
            check $"a committed page with a {name} that Chromium refuses is complete" (run.Exit = 0 && recorded = [ "failed" ]) (run.Output + read app defaultResult)
            check $"its evidence is VALID ({name})" (validation.Exit = 0) validation.Output
            check $"NEGATIVE CONTROL: a changed {name} stops the run being complete" (changed.Exit = 3) changed.Output
        ])

/// Chromium refuses local files in these frames too. The frame says whether any of its files was used.
let private refusedInFrames area =
    let content = """<link rel="stylesheet" href="BASEframe.css"><script src="BASEframe.js"></script><img alt="" src="BASEframe.svg"><p id="p">Text</p><script>
      setTimeout(() => parent.postMessage(typeof window.framed + getComputedStyle(p).color + document.images[0].naturalWidth, '*'), 400);</script>"""

    let escaped = content.Replace("BASE", "").Replace("&", "&amp;").Replace("\"", "&quot;")
    let inScript = System.Text.Json.JsonSerializer.Serialize content

    let made address sandbox =
        $"""<script>addEventListener('DOMContentLoaded', () => {{
          const html = {inScript}.replaceAll('BASE', location.href.replace(/[^/]*$/, ''));
          const made = document.createElement('iframe'); made.title = 'frame'; {sandbox} made.src = {address}; document.body.append(made); }});</script>"""

    let blob = "URL.createObjectURL(new Blob([html], { type: 'text/html' }))"

    // Holds the first state until the frame has answered, and fails the page when the frame used a file.
    let judge =
        """<script>const answer = new Promise(done => addEventListener('message', event => done(event.data)));
          const set = window.__perceptaSetState;
          window.__perceptaSetState = async state => {
            if (await answer !== 'undefinedrgb(0, 0, 0)0') document.querySelector('[data-percepta-region="evidence"]').remove();
            return set(state); };</script>"""

    let files = [ "frame.js", "window.framed = 1;"; "frame.css", "p { color: red; }"; "frame.svg", "<svg xmlns='http://www.w3.org/2000/svg' width='7' height='7'/>" ]

    [
        "sandboxed srcdoc", $"<iframe title=\"frame\" sandbox=\"allow-scripts\" srcdoc=\"{escaped}\"></iframe>"
        "blob:", made blob ""
        "sandboxed blob:", made blob "made.sandbox = 'allow-scripts';"
        "data:", made "'data:text/html,' + encodeURIComponent(html)" ""
        "sandboxed file", """<iframe title="frame" sandbox="allow-scripts" src="inner.html"></iframe>"""
    ]
    |> List.indexed
    |> List.collect (fun (index, (name, frame)) ->
        let app =
            create area $"refused-in-frame-{index}" [
                "index.html", withBody (judge + frame)
                "inner.html", "<!doctype html>" + content.Replace("BASE", "")
                yield! files
            ]

        let run = verify app
        let validation = validate app

        let isRecorded (file, _) =
            loadedAt file app
            |> List.exists (fun load -> text "outcome" load = "failed" && text "boundToSource" load = "true" && text "digest" load = sha256Of app file)

        let recorded = files |> List.forall isRecorded
        write app "frame.js" "window.framed = 2;"
        let changed = verify app

        [
            check $"files that Chromium refuses in a {name} frame are recorded and do not block" (run.Exit = 0 && recorded) (run.Output + read app defaultResult)
            check $"evidence with a {name} frame is VALID" (validation.Exit = 0) validation.Output
            check
                $"NEGATIVE CONTROL: a changed file in a {name} frame is refused with the true cause"
                (changed.Exit = 3 && changed.Output.Contains "frame.js (script, failed) differs from the commit")
                changed.Output
        ])

let private refusedByPolicy area =
    let app =
        create area "refused-by-policy" [
            "index.html", withHead """<meta http-equiv="Content-Security-Policy" content="img-src 'none'">""" |> insertBefore "</main>" """<img alt="" src="picture.svg">"""
            "picture.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>"
        ]

    let run = verify app
    write app "picture.svg" "<svg xmlns='http://www.w3.org/2000/svg' width='1'/>"
    let changed = verify app

    [
        check "a file that the page's own security policy refuses does not block" (run.Exit = 0) run.Output
        check "NEGATIVE CONTROL: a changed file behind such a policy is refused" (changed.Exit = 3) changed.Output
    ]

/// The browser gives this request up before it reads anything, as it can when a sound is sought.
let private givenUp area =
    let app =
        create area "given-up" [
            "index.html", withBody """<script>const gone = document.createElement('iframe'); gone.title = 'gone'; gone.src = 'gone.html'; document.body.append(gone); gone.remove();</script>"""
            "gone.html", "<!doctype html>"
        ]

    let run = verify app
    let loads = loadedAt "gone.html" app
    write app "gone.html" "<!doctype html><p>changed"
    let changed = verify app

    [
        check
            "a request that the browser gave up unread is recorded and does not block"
            (run.Exit = 0 && loads |> List.exists (fun load -> text "outcome" load = "failed" && text "digest" load <> ""))
            run.Output
        check "NEGATIVE CONTROL: a changed file whose request was given up is refused" (changed.Exit = 3 && changed.Output.Contains "gone.html") changed.Output
    ]

/// The page passes only when it sees what a page opened from the disk sees.
let private sameAsFromDisk area =
    let app =
        create area "same-as-from-disk" [
            "index.html",
            withHead """<link rel="stylesheet" href="app.css">"""
            |> insertBefore "</main>" """<img id="picture" alt="" src="picture.svg">"""
            |> insertBefore "</body>" """<script>addEventListener('load', () => {
              const refused = action => { try { action(); return false; } catch (error) { return error.name === 'SecurityError'; } };
              const paint = document.createElement('canvas').getContext('2d');
              paint.drawImage(picture, 0, 0);
              const same = refused(() => paint.getImageData(0, 0, 1, 1)) && refused(() => document.styleSheets[document.styleSheets.length - 1].cssRules)
                && location.href.endsWith('/index.html') && picture.naturalWidth === 7;
              if (!same) document.querySelector('[data-percepta-region="evidence"]').remove();
            });</script>"""
            "app.css", ".unused { color: red; }"
            "picture.svg", "<svg xmlns='http://www.w3.org/2000/svg' width='7' height='7'/>"
        ]

    let run = verify app
    [ check "a page is refused the same things as when Chromium opens it from the disk" (run.Exit = 0) run.Output ]

let private largeFile area =
    let app = create area "large-file" [ "index.html", withHead """<script src="large.js"></script>"""; "large.js", "//" + System.String('x', 60_000_000) ]
    let run = verify app
    [ check "a page with a 60 MB script is complete" (run.Exit = 0) run.Output ]

let private uncommittedState area =
    let untracked = create area "untracked-script" [ "index.html", withHead """<script src="new.js"></script>""" ]
    write untracked "new.js" "window.added = 1;"
    let untrackedRun = verify untracked

    let deleted = create area "deleted-image" [ "index.html", withBody """<img alt="" src="logo.svg">"""; "logo.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>" ]
    System.IO.File.Delete(System.IO.Path.Combine(deleted, "logo.svg"))
    let deletedRun = verify deleted

    let outside = create area "outside" [ "index.html", withHead """<script src="../outside.js"></script>""" ]
    write area "outside.js" "window.outside = 1;"
    let outsideRun = verify outside

    [
        check "NEGATIVE CONTROL: an uncommitted new file stops the run being complete" (untrackedRun.Exit = 3) untrackedRun.Output
        check "NEGATIVE CONTROL: a committed file missing from the disk stops the run being complete" (deletedRun.Exit = 3) deletedRun.Output
        check "NEGATIVE CONTROL: a file outside the repository stops the run being complete" (outsideRun.Exit = 3) outsideRun.Output
        check
            "a file outside the repository is recorded without its directory"
            (loadedAt "outside.js" outside |> List.exists (fun file -> text "origin" file = "outside-source"))
            (read outside defaultResult)
    ]

let private remoteFiles area =
    let port = startServer ()

    let app =
        create area "remote" [
            "index.html",
            withHead $"""<script src="http://user:TOKEN-USER@127.0.0.1:{port}/TOKEN-PATH/lib.js?key=TOKEN-QUERY#TOKEN-FRAGMENT"></script><script async src="http://127.0.0.1:{port}/moved?key=TOKEN-MOVED"></script>"""
            |> insertBefore "</body>" $"""<script>fetch('http://127.0.0.1:{port}/data?key=TOKEN-FETCH');
              fetch('http://127.0.0.1:{port}/never?key=TOKEN-OPEN');
              new Worker(URL.createObjectURL(new Blob(["importScripts('http://127.0.0.1:{port}/worker.js?key=TOKEN-WORKER')"])));
              new WebSocket('ws://127.0.0.1:{port}/socket?key=TOKEN-SOCKET');</script>"""
        ]

    let run = verify app
    let evidence = read app defaultResult
    let location = $"http://127.0.0.1:{port}"
    let remote = loadedAt location app
    let has kind outcome = remote |> List.exists (fun file -> text "resourceType" file = kind && text "outcome" file = outcome)
    let validation = validate app

    [
        check "NEGATIVE CONTROL: files from another origin stop the run being complete" (run.Exit = 3) run.Output
        check
            "a remote file is recorded by origin, with the digest of what arrived"
            (remote |> List.exists (fun file -> text "outcome" file = "loaded" && (text "digest" file).Length = 64 && text "origin" file = "remote"))
            evidence
        check "remote fetches are recorded" (has "fetch" "loaded") evidence
        check "redirects are recorded" (remote |> List.exists (fun file -> text "outcome" file = "redirected")) evidence
        check "a request that never finishes is recorded" (has "fetch" "unfinished") evidence
        check
            "a live connection is recorded"
            (loadedAt $"ws://127.0.0.1:{port}" app |> List.exists (fun file -> text "resourceType" file = "websocket"))
            evidence
        check
            "no user name, path, query or fragment of a remote address is written or printed"
            (not remote.IsEmpty && not ((evidence + run.Output).Contains "TOKEN-"))
            (evidence + run.Output)
        check "evidence with remote files is UNVERIFIABLE" (validation.Exit = 4) validation.Output
    ]

/// Core tests cover altered evidence whose digest was recomputed as well.
let private altered directory (change: JsonNode -> unit) =
    let node = report directory
    change node
    write directory defaultResult (node.ToJsonString())
    validate directory

let private tampering area =
    let app = create area "tampering" [ "index.html", withHead """<script src="app.js"></script>"""; "app.js", "window.app = 1;" ]
    let run = verify app
    let original = read app defaultResult

    let attempt change =
        write app defaultResult original
        altered app change

    let removed = attempt (fun node -> node.AsObject().Remove "loadedFiles" |> ignore)
    let emptied = attempt (fun node -> node["loadedFiles"] <- JsonArray())

    let unbound =
        attempt (fun node ->
            match node["loadedFiles"] with
            | null -> ()
            | files -> (files.AsArray() |> Seq.head)["boundToSource"] <- JsonValue.Create false)

    let rejects (reason: string) (result: CommandResult) =
        result.Exit = 3 && result.Output.Contains "PERCEPTA.EVIDENCE.SCHEMA_INVALID" && result.Output.Contains reason

    let relabelled = attempt (fun node -> node["schemaVersion"] <- JsonValue.Create "1.0.0")

    [
        check "the untouched evidence was complete" (run.Exit = 0) run.Output
        check "NEGATIVE CONTROL: evidence 1.1.0 without its loaded files is INVALID" (removed |> rejects "loadedFiles") removed.Output
        check "NEGATIVE CONTROL: evidence 1.1.0 with an empty file list is INVALID" (emptied |> rejects "At least one loaded file") emptied.Output
        check "NEGATIVE CONTROL: complete evidence with an unbound file is INVALID" (unbound |> rejects "not bound") unbound.Output
        check "NEGATIVE CONTROL: evidence 1.1.0 relabelled 1.0.0 is INVALID" (relabelled |> rejects "not part of evidence contract 1.0.0") relabelled.Output
    ]

let all area =
    [ everyKind; changedScript; changedDuringRun; refusedByBrowser; refusedInFrames; refusedByPolicy; givenUp; sameAsFromDisk; largeFile; uncommittedState; remoteFiles; tampering ] |> List.collect (fun group -> group area)
