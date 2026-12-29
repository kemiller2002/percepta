/// Code that no commit holds must never end up in a complete result, however it reaches the page.
module Percepta.Evidence.Tests.ForeignCodeTests

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Percepta.Core
open Percepta.Evidence.Tests.Workspace

let private withScript script =
    page |> insertBefore "</body>" $"<script>{script}</script>"

let private records kind directory =
    loadedFiles directory
    |> List.exists (fun file -> text "resourceType" file = kind && text "boundToSource" file = "false")

let private hiddenChannels area =
    let port = startServer ()
    let remote = $"http://127.0.0.1:{port}/remote.js?key=TOKEN-HIDDEN"

    [
        "shared_worker", $"new SharedWorker(\"data:text/javascript,importScripts('{remote}')\");"
        "worklet", $"new OfflineAudioContext(1, 1, 44100).audioWorklet.addModule('{remote}');"
        "rtcpeerconnection", "new RTCPeerConnection();"
        "webtransport", $"new WebTransport('https://127.0.0.1:{port}/').ready.catch(() => {{}});"
        "webtransport", $"new Worker(URL.createObjectURL(new Blob([\"new WebTransport('https://127.0.0.1:{port}/').ready.catch(() => {{}})\"])));"
        "network",
        $"const rules = document.createElement('script'); rules.type = 'speculationrules'; rules.textContent = JSON.stringify({{ prefetch: [{{ source: 'list', urls: ['{remote}'] }}] }}); document.body.append(rules);"
        "rtcpeerconnection", "new (RTCPeerConnection.prototype.constructor)();"
        "rtcpeerconnection", "new (webkitRTCPeerConnection.prototype.constructor)();"
    ]
    |> List.indexed
    |> List.collect (fun (index, (kind, script)) ->
        let app = create area $"hidden-{index}" [ "index.html", withScript script ]
        let kind = match index with 4 -> kind + " in a worker" | 6 | 7 -> $"{kind} through a prototype ({index})" | _ -> kind
        let run = verify app
        let validation = validate app

        [
            check $"NEGATIVE CONTROL: {kind} stops the run being complete" (run.Exit = 3 && records (kind.Split(' ')[0]) app) (run.Output + read app defaultResult)
            check $"evidence with {kind} is not VALID" (validation.Exit = 4) validation.Output
            check $"{kind}: no address is written" (not ((read app defaultResult + run.Output).Contains "TOKEN-")) run.Output
        ])

/// The committed script breaks the page and the foreign one does not, so exit 0 means foreign code ran.
let private committedScript = "addEventListener('DOMContentLoaded', () => document.querySelector('[data-percepta-region=\"evidence\"]').remove());"
let private foreignScript = "window.foreign = true;"

let private digestOf (script: string) = Encoding.UTF8.GetBytes script |> EvidenceEnvelope.sha256Bytes

let private swapped area =
    let app =
        create area "swapped" [
            "index.html",
            page
            |> insertBefore "</body>" (holding 1500)
            |> insertBefore "</head>" """<script src="app.js"></script>"""
            "app.js", committedScript
        ]

    /// Swaps in one step. Writing in place would also show the browser an empty file for a moment.
    let put script =
        write app "app.js.next" script
        IO.File.Move(IO.Path.Combine(app, "app.js.next"), IO.Path.Combine(app, "app.js"), true)

    /// Runs with the first script in place, swaps as told, and leaves the last one there.
    let attempt first (swap: (unit -> unit) -> Diagnostics.Process -> unit) last =
        put first
        let child, scriptWasRead = startWatched area app
        swap scriptWasRead child
        put last
        child.WaitForExit()

        let recorded = loadedAt "app.js" app |> List.map (text "digest") |> Set.ofList

        let foreignRan =
            ((report app)["results"]).AsArray()
            |> Seq.exists (fun result -> text "requirement" result = "structural" && text "status" result = "Passed")

        // What ran must be recorded, and so must what stands there at the end. Nothing else may be.
        let expected = Set [ digestOf (if foreignRan then foreignScript else committedScript); digestOf last ]
        child.ExitCode, foreignRan, recorded = expected, (if recorded = expected then "" else $"{recorded}")

    let flipping (scriptWasRead: unit -> unit) (child: Diagnostics.Process) =
        let reading = Task.Run(Action scriptWasRead)

        while not reading.IsCompleted && not child.HasExited do
            put foreignScript
            Thread.Sleep 5
            put committedScript
            Thread.Sleep 5

    let restoredBefore = attempt foreignScript (fun _ _ -> ()) committedScript
    let restoredAfter = attempt foreignScript (fun scriptWasRead _ -> scriptWasRead ()) committedScript
    let flipped = [ 1..5 ] |> List.map (fun _ -> attempt committedScript flipping committedScript)
    let late = attempt committedScript (fun scriptWasRead _ -> scriptWasRead ()) foreignScript
    let isRefused (exit, _, isRecorded, _) = exit = 3 && isRecorded

    [
        check "NEGATIVE CONTROL: a foreign script restored before the browser starts does not run" (restoredBefore = (3, false, true, "")) $"{restoredBefore}"
        check "NEGATIVE CONTROL: a foreign script restored after it was read is recorded by its digest" (restoredAfter = (3, true, true, "")) $"{restoredAfter}"
        check "NEGATIVE CONTROL: whichever script ran while two were swapped is the one recorded" (flipped |> List.forall isRefused) $"%A{flipped}"
        check "NEGATIVE CONTROL: a foreign script put in place after loading is recorded by its digest" (late = (3, false, true, "")) $"{late}"
    ]

let private networkLog area =
    let write name events =
        write area name $"""{{"constants": {{"logSourceType": {{"URL_REQUEST": 1, "WEB_TRANSPORT_CLIENT": 2}}}}, "events": [{events}]}}"""
        System.IO.Path.Combine(area, name)

    let isRefused path =
        try
            Percepta.Adapter.Playwright.NetworkLog.contacts path |> ignore
            false
        with :? IO.InvalidDataException ->
            true

    [
        check "NEGATIVE CONTROL: a network log without events is refused" (write "empty-log.json" "" |> isRefused) ""
        check "a network log with an event is read" (write "log.json" """{"source": {"type": 1}}""" |> isRefused |> not) ""
    ]

/// The committed page is good here, so only the digest taken when the browser asked can refuse the run.
let private restored area =
    let app =
        create area "restored" [
            "index.html", page |> insertBefore "</body>" (holding 1500) |> insertBefore "</head>" """<script src="app.js"></script>"""
            "app.js", "window.app = 'committed';"
        ]

    write app "app.js" foreignScript
    let child, scriptWasRead = startWatched area app
    scriptWasRead ()
    write app "app.js" "window.app = 'committed';"
    child.WaitForExit()
    let foreignDigest = digestOf foreignScript

    [
        check
            "the content the browser was given is recorded, not what stands there later"
            (child.ExitCode = 3 && loadedAt "app.js" app |> List.exists (fun file -> text "digest" file = foreignDigest))
            (read app defaultResult)
    ]

/// Evidence that claims a changed file for the commit, with every digest recomputed.
let private forged area =
    let app =
        create area "forged" [ "index.html", page |> insertBefore "</head>" """<script src="app.js"></script>"""; "app.js", "window.app = 1;" ]

    write app "app.js" "window.app = 2;"
    verify app |> ignore

    match EvidenceEnvelope.deserialize (read app defaultResult) with
    | Error errors -> [ check "the forged evidence can be prepared" false $"{errors}" ]
    | Ok report ->
        let claimed =
            { report with
                Outcome = EvidenceEnvelope.Satisfied
                LoadedFiles =
                    report.LoadedFiles
                    |> Option.map (List.map (fun file -> { file with BoundToSource = true; Reason = None })) }

        write app defaultResult (EvidenceEnvelope.serialize claimed)
        let validation = validate app

        [
            check
                "NEGATIVE CONTROL: the checker compares each loaded file with the commit, not only with the disk"
                (validation.Exit = 3
                 && validation.Output.Contains "PERCEPTA.EVIDENCE.LOADED_FILE_SOURCE_MISMATCH"
                 && not (validation.Output.Contains "PERCEPTA.EVIDENCE.DIGEST_MISMATCH"))
                validation.Output
        ]

let private names area =
    let replacement = "\uFFFD.js"

    let undecodable =
        create area "undecodable" [
            "index.html", page |> insertBefore "</head>" """<script src="%FF.js"></script>"""
            replacement, "window.app = 1;"
        ]

    // The committed U+FFFD name must not stand in for the undecodable one.
    runShell undecodable "printf 'window.foreign = 1;' > \"$(printf '\\377').js\""
    let undecodableRun = verify undecodable

    let folder =
        create area "folder" [ "index.html", page |> insertBefore "</body>" """<iframe title="folder" src="files/"></iframe>"""; "files/a.txt", "a" ]

    let folderRun = verify folder

    let replaced =
        create area "replaced" [ "index.html", page |> insertBefore "</head>" """<script src="app.js"></script>"""; "app.js", "window.app = 1;" ]

    write replaced "app.js" "window.foreign = 1;"
    runShell replaced "git replace \"$(git rev-parse HEAD:app.js)\" \"$(git hash-object -w app.js)\""
    let replacedRun = verify replaced

    [
        check "NEGATIVE CONTROL: a name that is not UTF-8 stops the run being complete" (undecodableRun.Exit = 3) undecodableRun.Output
        check "NEGATIVE CONTROL: a folder listing stops the run being complete" (folderRun.Exit = 3) folderRun.Output
        check "NEGATIVE CONTROL: a Git replacement object does not stand in for the commit" (replacedRun.Exit = 3) replacedRun.Output
    ]

let all area =
    [ hiddenChannels; networkLog; swapped; restored; forged; names ] |> List.collect (fun group -> group area)
