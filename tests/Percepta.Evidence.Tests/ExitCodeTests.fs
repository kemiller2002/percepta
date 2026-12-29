/// The adversarial experiment fails when it misses a fault, and workflows still upload its results.
module Percepta.Evidence.Tests.ExitCodeTests

open System
open System.IO
open Percepta.Adversarial.Tests
open Percepta.Evidence.Tests.Workspace

let private uploadStep workflow (artifact: string) =
    let steps =
        File.ReadAllText(Path.Combine(repositoryRoot, ".github", "workflows", workflow)).Split("\n      - ")

    steps
    |> Array.tryFind (fun step -> step.Contains "upload-artifact" && step.Contains $"name: {artifact}\n")
    |> Option.defaultValue ""

let all (_: string) =
    [
        check "every fault detected exits 0" (Gate.exitCode true [ true; true ] = 0) ""
        check "NEGATIVE CONTROL: one missed fault exits 3" (Gate.exitCode true [ true; false; true ] = 3) ""
        check "NEGATIVE CONTROL: no measured fault exits 3" (Gate.exitCode true [] = 3) ""
        check "NEGATIVE CONTROL: a failed control exits 2" (Gate.exitCode false [] = 2) ""
        for workflow, artifact in
            [
                "percepta-core.yml", "percepta-verification"
                "percepta-semantic-build.yml", "percepta-semantic-adversarial"
                "percepta-experiment-0002.yml", "percepta-experiment-0002-results"
            ] do
            let step = uploadStep workflow artifact
            check $"{workflow} uploads its results when a step failed" (step.Contains("if: always()", StringComparison.Ordinal)) step
    ]
