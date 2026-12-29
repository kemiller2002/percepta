/// Attempts that go wrong in unusual ways still say plainly what the result file is worth.
module Percepta.Evidence.Tests.AttemptTests

open System
open System.IO
open Percepta.Evidence.Tests.Workspace

let private monorepo area =
    let repository = create area "monorepo" []
    let app = Path.Combine(repository, "packages", "app")

    for file in [ contractPath; "index.html"; "blocked.json"; "legal.json" ] do
        write app file (read repository file)

    commit repository
    let first = verify app
    write app contractPath "{"
    let run = verify app
    let status = percepta app [ "status" ]

    [
        check "a project below the repository root completes" (first.Exit = 0) first.Output
        check
            "a project below the repository root does not keep a stale pass when its contract is unreadable"
            (run.Exit = 2 && not (status.Output.Contains "complete=true") && status.Output.Contains "DID NOT RUN")
            (run.Output + status.Output)
    ]

let private secretsInTheTarget area =
    let app = create area "secret-target" []
    let file = Uri(Path.Combine(app, "absent.html")).AbsoluteUri

    [
        "a missing file", "absent.html?key=TOKEN-A b TOKEN-B#TOKEN-C"
        "a file address", file + "?key=TOKEN-A#TOKEN-B"
        "an escaped file address", file + "%3Fkey=TOKEN-A"
        "a remote address", "https://user:TOKEN-A@example.invalid/page?key=TOKEN-B"
        "a malformed address", "http:/user:TOKEN-A@example.invalid/page?key=TOKEN-B"
        "another malformed address", "https//user:TOKEN-A@example.invalid?key=TOKEN-B#TOKEN-C"
        "an unusable address", "http://[bad?key=TOKEN-A"
    ]
    |> List.map (fun (name, target) ->
        let run = percepta app [ "verify"; "--contract"; contractPath; "--url"; target; "--fixture"; "blocked.json" ]
        let written = run.Output + read app defaultResult

        check
            $"{name}: nothing after ? or #, and no credentials, are written or printed"
            (run.Exit = 2 && text "outcome" (report app) = "did-not-run" && not (written.Contains "TOKEN-"))
            $"exit {run.Exit}: {written}")

let private cannotRename area =
    let app = create area "cannot-rename" []
    verify app |> ignore
    let digest = (sha256Of app defaultResult).Substring(0, 12)
    let occupied = defaultResult.Replace(".json", $".superseded-{digest}.json")
    write app (occupied + "/occupied.txt") ""
    let run = verify app

    [
        check
            "an old pass that cannot be renamed stops the run with a clear message"
            (run.Exit = 2 && run.Output.Contains "DID NOT RUN" && run.Output.Contains "cannot be moved aside")
            $"exit {run.Exit}: {run.Output}"
    ]

let private pageHolding milliseconds = page |> insertBefore "</body>" (holding milliseconds)

let private runIdNow app = text "runId" (report app)

/// Waits until this run has put its own placeholder in place of the earlier result.
let private waitForPlaceholder child app earlier =
    waitFor child (fun () ->
        try
            not (List.contains (runIdNow app) ("" :: earlier))
        with _ ->
            // The file is being written.
            false)

let private twoRuns area =
    let app = create area "two-runs" [ "index.html", pageHolding 5000 ]
    use first = startPercepta app verifyArguments
    waitForPlaceholder first app []
    let second = verify app
    first.WaitForExit()
    let firstStands = text "complete" (report app) = "true"
    let firstRun = runIdNow app

    // A run that cannot see the lock, as on another machine sharing the folder.
    let elsewhere = Path.Combine(area, "other-temporary-folder")
    Directory.CreateDirectory elsewhere |> ignore
    use older = startPercepta app verifyArguments
    waitForPlaceholder older app [ firstRun ]
    let newer = perceptaWith [ "TMPDIR", elsewhere ] app verifyArguments
    let newest = read app defaultResult
    older.WaitForExit()

    [
        check
            "a second run for the same result stops with a clear message"
            (second.Exit = 2 && second.Output.Contains "Another run")
            $"exit {second.Exit}: {second.Output}"
        check "the first run is not disturbed" (first.ExitCode = 0 && firstStands) $"exit {first.ExitCode}"
        check
            "an older run that finishes first or last never replaces the newer result"
            (newer.Exit = 0 && older.ExitCode = 3 && read app defaultResult = newest)
            $"newer {newer.Exit}, older {older.ExitCode}"
    ]

let private olderFinishesLast area =
    let app = create area "older-last" [ "index.html", pageHolding 6000 ]
    let elsewhere = Path.Combine(area, "another-temporary-folder")
    Directory.CreateDirectory elsewhere |> ignore
    use older = startPercepta app verifyArguments
    waitForPlaceholder older app []
    let newer = perceptaWith [ "TMPDIR", elsewhere ] app [ "verify"; "--contract"; contractPath; "--fixture"; "blocked.json" ]
    let newest = read app defaultResult
    older.WaitForExit()

    [
        check
            "an older run that finishes last does not replace a newer result with its pass"
            (newer.Exit = 2 && older.ExitCode = 3 && read app defaultResult = newest)
            (read app defaultResult)
    ]

let private unattributed area =
    let app = create area "unattributed" []
    verify app |> ignore
    let mistyped = percepta app [ "verify"; "--contract"; "nowhere.json"; "--url"; "index.html" ]
    let status = percepta app [ "status" ]
    let again = verify app
    let cleared = percepta app [ "status" ]

    [
        check
            "status says that the last attempt could not be tied to a contract"
            (mistyped.Exit = 2 && status.Output.Contains "LAST ATTEMPT DID NOT RUN" && status.Output.Contains "nowhere.json")
            status.Output
        check
            "the note goes away with the next attempt that names a contract"
            (again.Exit = 0 && not (cleared.Output.Contains "LAST ATTEMPT"))
            cleared.Output
    ]

let private olderContract area =
    let app = create area "older-contract" []
    verify app |> ignore
    write app defaultResult (publishedEvidence ())
    let validation = validate app

    [
        check
            "the validation result itself says that 1.0.0 evidence does not cover loaded files"
            (validation.Output.Contains "\"notes\"" && validation.Output.Contains "does not record the files")
            validation.Output
    ]

let all area =
    [ monorepo; secretsInTheTarget; cannotRename; twoRuns; olderFinishesLast; unattributed; olderContract ]
    |> List.collect (fun group -> group area)
