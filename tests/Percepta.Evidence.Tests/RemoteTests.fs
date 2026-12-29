/// The Git remote names the repository of the evidence. Ordinary remotes must verify and then validate.
module Percepta.Evidence.Tests.RemoteTests

open Percepta.Evidence.Tests.Workspace

/// Stands for a password or token. It is synthetic.
let private secret = "SECRETVALUE"

let private ordinary =
    [
        $"https://user:{secret}@github.com/synthetic/app.git", "synthetic/app"
        "git@github.com:synthetic/app.git", "synthetic/app"
        $"https://{secret}@example.invalid/@scope/app.git?token={secret}", "https://example.invalid/@scope/app"
        "https://bücher.example/a;b/c:d&e.git", "https://bücher.example/a;b/c:d&e"
        "https://example.invalid/a@b/c%40d", "https://example.invalid/a@b/c%40d"
        $"ssh://git:{secret}@example.invalid/synthetic/app.git", "ssh://git@example.invalid/synthetic/app"
        "ssh://alice@example.invalid/~/app", "ssh://alice@example.invalid/~/app"
        "ssh://git@example.invalid:/o/r", "ssh://git@example.invalid:/o/r"
        "alice@example.invalid:app", "alice@example.invalid:app"
        "[git@example.invalid:2222]:o/r", "[git@example.invalid:2222]:o/r"
        "codecommit::us-east-1://profile@my-repo", "codecommit::us-east-1://my-repo"
        "file:///C:/repos/r", "file:///C:/repos/r"
        "file://server/share/r", "file://server/share/r"
        "/srv/R&D/anna's [a] {b}/k=v:w@x 50%/r.git", "/srv/R&D/anna's [a] {b}/k=v:w@x 50%/r"
        "../sibling.git", "../sibling"
        "..", ".."
        "~/r", "~/r"
        "r.git", "r"
        "repos/r", "repos/r"
        @"C:\work\r", @"C:\work\r"
    ]

let private setRemote app (remote: string) =
    let quoted = remote.Replace("'", @"'\''")
    runShell app $"git remote set-url origin '{quoted}'"

let private leaks app (run: CommandResult) =
    run.Output.Contains secret || (read app defaultResult).Contains secret

let private ordinaryRemotes area =
    let app = create area "ordinary-remotes" []

    ordinary
    |> List.map (fun (remote, expected) ->
        setRemote app remote
        let run = verify app
        let validation = validate app

        check
            $"the evidence names the repository {expected} without a secret, and is VALID"
            (run.Exit = 0 && validation.Exit = 0 && not (leaks app run) && not (run.Output.Contains "NOTE:") && text "repository" (report app) = expected)
            ($"exit {run.Exit} {validation.Exit}: {validation.Output} " + text "repository" (report app)))

/// Percepta does not guess what these remotes are, so they name no repository.
let private strangeRemotes area =
    [ $"https::https://user:{secret}@host/a"; $"ssh://git@host/a?token={secret}" ]
    |> List.mapi (fun index remote ->
        let app = create area $"strange-remote-{index}" []
        setRemote app remote
        let run = verify app
        let validation = validate app

        [
            check
                $"an unusual remote ({index}) is left out of the evidence, and verify says that it cannot validate and what to do"
                (run.Exit = 0
                 && not (leaks app run)
                 && (text "repository" (report app)).Contains "left out"
                 && [ "NOTE:"; "will never validate"; "git remote set-url origin"; "run verify again" ] |> List.forall run.Output.Contains)
                (run.Output + text "repository" (report app))
            check
                $"NEGATIVE CONTROL: evidence for an unusual remote ({index}) does not validate, not even here"
                (validation.Exit = 3
                 && [ "REPOSITORY_MISMATCH"; "not recognised"; "git remote set-url origin" ] |> List.forall validation.Output.Contains)
                validation.Output
        ])
    |> List.concat

let private otherUser area =
    let app = create area "other-user" []

    [ "alice@example.invalid:app", "bob@example.invalid:app"; "ssh://alice@example.invalid/~/app", "ssh://bob@example.invalid/~/app" ]
    |> List.map (fun (verified, validated) ->
        setRemote app verified
        let run = verify app
        setRemote app validated
        let validation = validate app

        check
            $"NEGATIVE CONTROL: evidence for {verified} is not for {validated}"
            (run.Exit = 0 && validation.Exit = 3 && validation.Output.Contains "REPOSITORY_MISMATCH")
            validation.Output)

let all area =
    [ ordinaryRemotes; strangeRemotes; otherUser ] |> List.collect (fun group -> group area)
