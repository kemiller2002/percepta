/// A run that cannot start or stops early never leaves an earlier pass standing as the result.
module Percepta.Evidence.Tests.StaleResultTests

open System
open System.IO
open Percepta.Evidence.Tests.Workspace

let private noBrowser area =
    let empty = Path.Combine(area, "no-browsers")
    Directory.CreateDirectory empty |> ignore
    [ "PLAYWRIGHT_BROWSERS_PATH", empty ]

let private saysItDidNotRun directory =
    let result = report directory
    text "outcome" result = "did-not-run" && text "complete" result = "false" && text "reason" result <> ""

let private passedApp area name =
    let app = create area name []
    let run = verify app

    if run.Exit <> 0 then
        failwith $"The first run must pass: {run.Output}"

    app

let private browserMissing area =
    let app = passedApp area "browser-missing"
    let earlier = read app defaultResult
    let run = perceptaWith (noBrowser area) app verifyArguments
    let missingSaysSo = saysItDidNotRun app
    let again = perceptaWith (noBrowser area) app verifyArguments
    let status = percepta app [ "status" ]
    let validation = validate app
    let kept = supersededFiles app |> List.map File.ReadAllText
    let recovered = verify app

    [
        check "without a browser the run exits 3, as the guide says" (run.Exit = 3) run.Output
        check "without a browser the result says the run did not happen" missingSaysSo (read app defaultResult)
        check "without a browser the message says so" (run.Output.Contains "DID NOT RUN") run.Output
        check "status shows that the run did not happen" (status.Output.Contains "DID NOT RUN" && not (status.Output.Contains "complete=true")) status.Output
        check
            "the checker rejects the result and says why"
            (validation.Exit = 3 && validation.Output.Contains "PERCEPTA.EVIDENCE.DID_NOT_RUN")
            validation.Output
        check "the earlier evidence is kept unchanged, once, under another name" (again.Exit = 3 && kept = [ earlier ]) $"{kept.Length} kept"
        check "a later good run completes" (recovered.Exit = 0) recovered.Output
    ]

let private cannotStart area =
    let attempt name expected prepare arguments =
        let app = passedApp area name
        let earlier = read app defaultResult
        prepare app
        let run = percepta app arguments
        let status = percepta app [ "status" ]

        [
            check $"{name}: exits {expected}" (run.Exit = expected) $"exit {run.Exit}: {run.Output}"
            check $"{name}: the old pass is not left as the result" (saysItDidNotRun app) (read app defaultResult)
            check $"{name}: status does not show a pass" (not (status.Output.Contains "complete=true")) status.Output
            check $"{name}: the old evidence is kept" (supersededFiles app |> List.map File.ReadAllText = [ earlier ]) ""
        ]

    let nothing (_: string) = ()
    let withoutUrl = [ "verify"; "--contract"; contractPath; "--fixture"; "blocked.json" ]

    [
        attempt "missing url" 2 nothing withoutUrl
        attempt "missing fixture" 2 nothing (verifyArguments @ [ "--fixture"; "absent.json" ])
        attempt "uncommitted page" 2 (fun app -> write app "index.html" (page + "<!-- changed -->")) verifyArguments
        attempt "invalid contract" 2 (fun app -> write app contractPath """{ "schemaVersion": 1, "screen": "investigation-workspace" }""") verifyArguments
        attempt "unreadable contract" 2 (fun app -> write app contractPath "{") verifyArguments
        attempt "deleted contract" 2 (fun app -> File.Delete(Path.Combine(app, contractPath))) verifyArguments
        attempt
            "unreadable fixture"
            2
            (fun app ->
                write app "legal.json" "{"
                commit app)
            verifyArguments
    ]
    |> List.concat

let private stopsEarly area =
    let throwing =
        create area "throwing-page" [
            "index.html",
            page |> insertBefore "</body>" """<script>(() => { let calls = 0; const set = window.__perceptaSetState;
              window.__perceptaSetState = state => { if (++calls > 3) throw new Error('stopped at https://example.invalid/TOKEN-PATH?key=TOKEN-QUERY'); return set(state); }; })();</script>"""
        ]

    let run = verify throwing

    let hanging =
        create area "hanging-page" [
            "index.html", page |> insertBefore "</body>" "<script>window.__perceptaSetState = () => new Promise(() => {});</script>"
        ]

    use child = startPercepta hanging verifyArguments
    waitFor child (fun () -> File.Exists(Path.Combine(hanging, defaultResult)))
    child.Kill true
    child.WaitForExit()

    let stoppedBy signal =
        let folder = temporaryFolder area
        let privateFolders () = Directory.GetDirectories(folder, "percepta-*")
        use child = startPerceptaWith [ "TMPDIR", folder ] hanging verifyArguments
        waitFor child (fun () -> privateFolders () |> Array.exists (fun kept -> File.Exists(Path.Combine(kept, "network.json"))))
        let existed = privateFolders().Length = 1
        runShell hanging $"kill -{signal} {child.Id}"
        child.WaitForExit()
        let left = privateFolders ()

        check
            $"a run stopped by {signal} removes its network log and says it did not finish"
            (existed && left.Length = 0 && child.ExitCode <> 0 && saysItDidNotRun hanging)
            $"existed {existed}, left {left.Length}, exit {child.ExitCode}"

    let signals = [ "TERM"; "INT" ] |> List.map stoppedBy

    [
        check "a run that stops early exits 3 and says so" (run.Exit = 3 && saysItDidNotRun throwing) (run.Output + read throwing defaultResult)
        check
            "an address in a page's error is reduced to its origin"
            (saysItDidNotRun throwing && not ((run.Output + read throwing defaultResult).Contains "TOKEN-"))
            (run.Output + read throwing defaultResult)
        check "a run that is killed leaves a result saying it did not finish" (saysItDidNotRun hanging) (read hanging defaultResult)
        yield! signals
    ]

let private unexpectedFault area =
    let app = passedApp area "unexpected-fault"
    let output = ".percepta/evidence/application-verification.json"
    write app output """{"schema":"percepta.application-verification/1","complete":true}"""
    let bound = Path.Combine(repositoryRoot, "tests", "fixtures", "bound-app")

    let contracts = Path.Combine(area, "unreadable-contracts")
    Directory.CreateDirectory contracts |> ignore
    runShell contracts "ln -s /nowhere contract.json"

    let run =
        percepta app [
            "verify-app"; "--base-url"; "."
            "--bindings"; Path.Combine(bound, "bindings.json")
            "--contracts"; contracts
        ]

    [
        check
            "an unexpected fault exits 10 without a stack trace and leaves no old pass"
            (run.Exit = 10
             && not (run.Output.Contains "Unhandled")
             && (read app output).Contains "unexpected fault"
             && (read app output).Contains "did-not-run")
            $"exit {run.Exit}: {run.Output}"
    ]

let private olderCommit area =
    let app = passedApp area "older-commit"
    write app "notes.txt" "later work"
    commit app
    let status = percepta app [ "status" ]

    [ check "status marks evidence for another commit as stale" (status.Output.Contains "STALE") status.Output ]

let private application area =
    let app = passedApp area "application"
    let output = ".percepta/evidence/application-verification.json"
    let earlier = """{"schema":"percepta.application-verification/1","complete":true}"""
    write app output earlier
    let run = percepta app [ "verify-app"; "--base-url"; "." ]
    let result = Text.Json.Nodes.JsonNode.Parse(read app output)

    [
        check "verify-app without bindings exits 2" (run.Exit = 2) run.Output
        check
            "verify-app that cannot start does not leave the old pass as the result"
            (text "outcome" result = "did-not-run" && text "complete" result = "false")
            (result.ToJsonString())
        check "verify-app keeps the old report" (supersededFiles app |> List.map File.ReadAllText = [ earlier ]) ""
    ]

let all area =
    [ browserMissing; cannotStart; stopsEarly; unexpectedFault; olderCommit; application ] |> List.collect (fun group -> group area)
