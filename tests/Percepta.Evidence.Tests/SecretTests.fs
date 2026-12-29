/// Addresses can hold secrets. No command prints or writes them, and every command says that it left them out.
module Percepta.Evidence.Tests.SecretTests

open System
open System.IO
open System.Text.Json.Nodes
open Percepta.Evidence.Tests.Workspace

/// Stands for a password or token. It is synthetic.
let private secret = "SECRETVALUE"

let private boundApp = Path.Combine(repositoryRoot, "tests", "fixtures", "bound-app")
let private bindings = Path.Combine(boundApp, "bindings.json")
let private contracts = Path.Combine(boundApp, "contracts")
let private applicationResult = ".percepta/evidence/application-verification.json"

let private addresses =
    [
        "a query alone", $"?token={secret}"
        "a malformed address", $"http://user:{secret}@[bad"
        "a whole address", $"http://user:{secret}@127.0.0.1:9/app?token={secret}#{secret}"
        "an address without a scheme", $"user:{secret}@host/x.json"
        "a query with a space", $"a b.json?key=1 {secret}"
        "a password with a quote", $"http://user:a'{secret}@127.0.0.1:9/"
        "a line break", $"http://user:{secret}\n{secret}@127.0.0.1:9/a"
        "encoded separators", $"http://user%%3A{secret}%%40host/a"
    ]

/// Everything a command left behind: its output, the text of every file, and the names of the files.
let private leftBy app (run: CommandResult) =
    Directory.GetFiles(app, "*", SearchOption.AllDirectories)
    |> Array.filter (fun file -> not (file.Contains "/.git/"))
    |> Array.collect (fun file -> [| Path.GetRelativePath(app, file); File.ReadAllText file |])
    |> Array.append [| run.Output |]

let private leaks app run =
    leftBy app run |> Array.filter _.Contains(secret)

let private saysLeftOut (text: string) = text.Contains "left out"

let private application baseUrl =
    [ "verify-app"; "--base-url"; baseUrl; "--bindings"; bindings; "--contracts"; contracts; "--ready-timeout-ms"; "500" ]

/// The option as given first is the one that counts.
let private commands =
    [
        "verify --url", fun address -> [ "verify"; "--contract"; contractPath; "--url"; address ]
        "verify --contract", fun address -> "verify" :: "--contract" :: address :: List.tail verifyArguments
        "verify --fixture", fun address -> "verify" :: "--fixture" :: address :: List.tail verifyArguments
        "verify --semantic-review", fun address -> verifyArguments @ [ "--semantic-review"; address ]
        "verify-app --bindings", fun address -> "verify-app" :: "--bindings" :: address :: List.tail (application ".")
        "verify-app --contracts", fun address -> "verify-app" :: "--contracts" :: address :: List.tail (application ".")
        "compile --contract", fun address -> [ "compile"; "--contract"; address ]
        "doctor --contract", fun address -> [ "doctor"; "--contract"; address ]
        "status --evidence", fun address -> [ "status"; "--evidence"; address ]
        "validate-evidence --evidence", fun address -> [ "validate-evidence"; "--evidence"; address ]
        "spec-preflight --machines", fun address -> [ "spec-preflight"; "--machines"; address ]
    ]

let private everyCommand area =
    let app = create area "every-command" []

    commands
    |> List.collect (fun (command, arguments) ->
        addresses
        |> List.map (fun (name, address) ->
            // A leak of one command must not count against the next.
            runShell app "rm -rf .percepta/evidence"
            let run = percepta app (arguments address)
            let leaked = leaks app run

            check
                $"{command} with {name} leaves the secret out and says so"
                (leaked.Length = 0 && saysLeftOut run.Output && not (run.Output.Contains "Unhandled"))
                ($"exit {run.Exit}: {run.Output}\n" + String.concat "\n" leaked)))

let private baseUrl area =
    let app = create area "base-url" []

    let refused =
        addresses
        |> List.filter (fun (name, _) -> not (List.contains name [ "a whole address"; "a password with a quote"; "a line break" ]))
        |> List.map (fun (name, address) ->
            runShell app "rm -rf .percepta/evidence"
            let run = percepta app (application address)
            let result = JsonNode.Parse(read app applicationResult)

            check
                $"verify-app refuses {name} as --base-url and leaves the secret out"
                (run.Exit = 2
                 && (leaks app run).Length = 0
                 && text "outcome" result = "did-not-run"
                 && (text "reason" result).Contains "--base-url"
                 && saysLeftOut (text "reason" result))
                $"exit {run.Exit}: {run.Output} {result.ToJsonString()}")

    let noFolder = percepta app (application "no-such-folder")
    let hostOnly = percepta app (application "localhost:4321")
    let whole = percepta app (application (snd addresses[2]))
    let result = JsonNode.Parse(read app applicationResult)
    let bound = result["screens"].AsArray() |> Seq.filter (fun screen -> not (isNull screen["url"])) |> List.ofSeq
    let leftOut (node: JsonNode) (name: string) = if isNull node[name] then [] else [ for part in node[name].AsArray() -> string part ]

    let folder = percepta app (application boundApp)
    let folderResult = JsonNode.Parse(read app applicationResult)

    [
        yield! refused
        check "verify-app refuses a folder that does not exist" (noFolder.Exit = 2 && noFolder.Output.Contains "no-such-folder") noFolder.Output
        check "verify-app refuses an address without http:// and says so" (hostOnly.Exit = 2 && hostOnly.Output.Contains "http://") hostOnly.Output
        check
            "verify-app reports a usable address without its secrets, and names the parts it left out"
            ((leaks app whole).Length = 0
             && text "baseUrl" result = "http://127.0.0.1:9/app"
             && leftOut result "baseUrlLeftOut" = [ "user name and password"; "query"; "fragment" ]
             && not bound.IsEmpty
             && bound
                |> List.forall (fun screen ->
                    text "url" screen = "http://127.0.0.1:9/index.html" && leftOut screen "urlLeftOut" = [ "user name and password"; "fragment" ]))
            (result.ToJsonString())
        check
            "verify-app still accepts a folder, and names no part when nothing was left out"
            (folder.Exit = 3 && (text "baseUrl" folderResult).EndsWith "/bound-app/" && leftOut folderResult "baseUrlLeftOut" = [])
            (folder.Output + folderResult.ToJsonString())
    ]

/// The bindings are in the repository, so what they say is no secret. What `--base-url` adds still is.
let private committedQuery area =
    let bound =
        (File.ReadAllText bindings)
            .Replace("index.html#/workspace", "missing.html?screen=investigation-workspace#/workspace")
            .Replace("../indy-init/", "")

    let app = create area "committed-query" [ "bindings.json", bound; "missing.html", "<title>Synthetic</title>" ]
    let port = startServer ()

    let run =
        percepta app [
            "verify-app"; "--base-url"; $"http://user:{secret}@127.0.0.1:{port}/?token={secret}"
            "--bindings"; "bindings.json"; "--contracts"; contracts; "--ready-timeout-ms"; "500"
        ]

    let recorded = JsonNode.Parse(read app applicationResult)

    let result =
        [ for screen in recorded["screens"].AsArray() do for record in screen["evidence"].AsArray() -> text "reason" record ]
        |> String.concat "\n"

    [
        check
            "a message keeps the words of the committed bindings, and no secret of --base-url"
            (run.Exit = 3 && (leaks app run).Length = 0 && result.Contains "Expected screen 'investigation-workspace' was not rendered")
            $"exit {run.Exit}: {run.Output} {result}"
    ]

let private pathsWithMarks area =
    let app = create area "marks" []
    let copy name = runShell app $"mkdir -p sub && cp -r '{boundApp}' 'sub/{name}'"
    [ "a@b"; "C#"; "why?"; "50%25" ] |> List.iter copy

    let reported address =
        let run = percepta app (application address)
        let result = JsonNode.Parse(read app applicationResult)
        let url = result["screens"].AsArray() |> Seq.map (fun screen -> screen["url"]) |> Seq.find (isNull >> not) |> string
        run, text "baseUrl" result, url, isNull result["baseUrlLeftOut"]

    let shows address (expected: string) =
        let run, baseUrl, url, nothingLeftOut = reported address

        check
            $"--base-url {address} is reported as it is"
            (baseUrl.EndsWith expected && url.EndsWith(expected + "index.html") && nothingLeftOut)
            $"{baseUrl} {url} {nothingLeftOut} {run.Output}"

    let atRoot address expected =
        let _, baseUrl, _, nothingLeftOut = reported address
        check $"--base-url {address} keeps its path" (baseUrl = expected && nothingLeftOut) $"{baseUrl} {nothingLeftOut}"

    let output option value =
        let run = percepta app (verifyArguments @ [ option; value ])
        check $"{option} takes the path {value}" (run.Exit = 0) $"exit {run.Exit}: {run.Output}"

    let refused = percepta app (verifyArguments @ [ "--out"; $"http://user:{secret}@host/x.json" ])

    [
        atRoot "http://127.0.0.1:9/@scope/app/" "http://127.0.0.1:9/@scope/app/"
        atRoot "http://127.0.0.1:9/pkg@1.2.3/" "http://127.0.0.1:9/pkg@1.2.3/"
        shows "sub/a@b" "/sub/a@b/"
        shows "sub/C#" "/sub/C%23/"
        shows "sub/why?" "/sub/why%3F/"
        shows "sub/50%25" "/sub/50%2525/"
        output "--out" ".percepta/evidence/a?b.json"
        output "--out" "x:y@z/a.json"
        output "--screenshots" "x:y@z/shots"
        check
            "--out refuses an address without repeating its secrets"
            (refused.Exit = 2 && (leaks app refused).Length = 0 && saysLeftOut refused.Output)
            refused.Output
    ]

let private otherTexts area =
    let app = create area "other-texts" []
    verify app |> ignore
    let sourceRoot = percepta app [ "validate-evidence"; "--evidence"; defaultResult; "--source-root"; $"user:{secret}@h/x" ]
    let quoted = percepta app (application $"http://user:a'{secret}@127.0.0.1:9/")
    let reason = "Synthetic: answer yes #3 of 4, really?yes"

    let failing =
        create area "page-error" [
            "index.html",
            page |> insertBefore "</body>" $"<script>window.__perceptaSetState = () => {{ throw new Error('{reason}'); }};</script>"
        ]

    let failed = verify failing

    [
        check
            "validate-evidence --source-root leaves the secret out"
            (sourceRoot.Exit = 4 && (leaks app sourceRoot).Length = 0 && saysLeftOut sourceRoot.Output)
            $"exit {sourceRoot.Exit}: {sourceRoot.Output}"
        check "a password with a quote is in no browser error" (quoted.Exit = 3 && (leaks app quoted).Length = 0) (String.concat "\n" (leaks app quoted))
        check "a page error keeps all its words" (failed.Exit = 3 && (text "reason" (report failing)).Contains reason) (text "reason" (report failing))
    ]

let private incompleteResult area =
    let app = create area "incomplete-result" [ "index.html", page |> insertBefore "</head>" """<script src="app.js"></script>""" |> insertBefore "</body>" (holding 4000); "app.js", "//" ]
    let arguments = verifyArguments |> String.concat " "
    let script = $"dotnet '{cliPath}' {arguments} & sleep 4; : > {defaultResult}; wait $!"
    let run = runResult app script

    [
        check
            "a result file that was cut short is not blamed on a newer run"
            (run.Exit = 3 && not (run.Output.Contains "newer run") && run.Output.Contains "incomplete" && not ((read app defaultResult).Contains "satisfied"))
            $"exit {run.Exit}: {run.Output}"
    ]

let private review area =
    let address = $"https://user:{secret}@ci.invalid/run/5?token={secret}#{secret}"

    let app =
        create area "review" [
            "review.json",
            $"""{{"status":"failed","reason":"See {address} for more.","summary":"Seen at {address}","evidenceReferences":["{address}","index.html"]}}"""
        ]

    let run = percepta app (verifyArguments @ [ "--semantic-review"; "review.json" ])
    let result = report app

    let record =
        (result["results"]).AsArray() |> Seq.find (fun item -> text "kind" item = "semantic-visual-review" || text "source" item = "external-semantic-review")

    let references = [ for reference in (record["evidenceReferences"]).AsArray() -> string reference ]
    // The review itself is a committed input, so only what Percepta wrote counts.
    let written = run.Output + read app defaultResult

    [
        check
            "a review's addresses are recorded without their secrets, and the evidence says so"
            (not (written.Contains secret) && references = [ "https://ci.invalid/run/5"; "index.html" ] && saysLeftOut (text "summary" record))
            (record.ToJsonString() + run.Output)
    ]

let private unexpected area =
    let app = create area "unexpected" []
    let name = $"x.json?token={secret}"
    let broken = Path.Combine(area, "broken")
    Directory.CreateDirectory broken |> ignore
    runShell broken "ln -s /nowhere broken.json"

    let withResult =
        percepta app [ "verify-app"; "--base-url"; "."; "--bindings"; bindings; "--contracts"; broken ]

    let withoutResult = percepta app [ "compile"; "--contract"; name ]

    [
        check
            "an unexpected fault names the result file that holds the reason"
            (withResult.Exit = 10
             && withResult.Output.Contains "Reference "
             && withResult.Output.Contains(Path.Combine(app, applicationResult))
             && (read app applicationResult).Contains "unexpected fault")
            $"exit {withResult.Exit}: {withResult.Output}"
        check
            "an unexpected fault without a result file states the reason itself, without secrets"
            (withoutResult.Exit = 10 && withoutResult.Output.Contains "x.json" && (leaks app withoutResult).Length = 0)
            $"exit {withoutResult.Exit}: {withoutResult.Output}"
    ]

let all area =
    [ everyCommand; baseUrl; committedQuery; pathsWithMarks; otherTexts; incompleteResult; review; unexpected ] |> List.collect (fun group -> group area)
