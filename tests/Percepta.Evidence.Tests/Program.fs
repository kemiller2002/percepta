// End-to-end tests of what `percepta` writes as evidence (docs/PERCEPTA-EVIDENCE-CONTRACT.md).
// They use synthetic repositories in a temporary folder, a local web server and a real browser.
module Percepta.Evidence.Tests.Program

open System
open System.IO
open Percepta.Evidence.Tests.Workspace

[<EntryPoint>]
let main arguments =
    let area = Directory.CreateTempSubdirectory("percepta-evidence-tests-").FullName

    let groups =
        [ "loaded-files", LoadedFileTests.all; "stale-results", StaleResultTests.all; "foreign-code", ForeignCodeTests.all
          "checkouts", CheckoutTests.all; "attempts", AttemptTests.all; "temporary-folder", TemporaryFolderTests.all; "secrets", SecretTests.all; "remotes", RemoteTests.all; "exit-codes", ExitCodeTests.all ]
        |> List.filter (fun (name, _) -> arguments.Length = 0 || Array.contains name arguments)

    try
        let runGroup (name, group) =
            printfn "== %s" name
            let watch = Diagnostics.Stopwatch.StartNew()
            let checks: Check list = group area

            for item in checks do
                printfn "%s %s" (if item.Passed then "PASS" else "FAIL") item.Name

                if not item.Passed then
                    printfn "     %s" (item.Detail.Substring(0, min 1500 item.Detail.Length))

            printfn "== %s: %d checks in %.0f s" name checks.Length watch.Elapsed.TotalSeconds
            checks

        let checks = groups |> List.collect runGroup
        let failures = checks |> List.filter (_.Passed >> not)

        if checks.IsEmpty || not failures.IsEmpty then
            eprintfn "Percepta.Evidence.Tests: %d of %d check(s) failed." failures.Length checks.Length
            1
        else
            printfn "Percepta.Evidence.Tests: all %d checks passed." checks.Length
            0
    finally
        // .NET cannot delete a file whose name is not UTF-8.
        runShell "/" $"rm -rf '{area}'"
