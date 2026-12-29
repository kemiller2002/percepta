/// A clean checkout is the commit, even when Git changes the bytes on the way to the disk.
module Percepta.Evidence.Tests.CheckoutTests

open System.IO
open Percepta.Core
open Percepta.Evidence.Tests.Workspace

let private withScripts names =
    let tags = names |> List.map (fun name -> $"<script src=\"{name}\"></script>") |> String.concat ""
    page |> insertBefore "</head>" tags

let private checkOutAgain app =
    runShell app "git ls-files -z | xargs -0 rm -f && git checkout -q -- . && test -z \"$(git status --porcelain)\""

let private passes name (app: string) =
    let run = verify app
    let validation = validate app

    [
        check $"{name}: a clean checkout is complete" (run.Exit = 0) run.Output
        check $"{name}: its evidence is VALID" (validation.Exit = 0) validation.Output
    ]

let private inputNamed name app =
    ((report app)["inputs"]).AsArray() |> Seq.filter (fun input -> text "path" input = name) |> List.ofSeq

let private says conversion files =
    not (List.isEmpty files) && files |> List.forall (fun file -> text "gitConversion" file = conversion)

/// Evidence that hides how a file was matched, with its digests recomputed.
let private hidingConversion app =
    match EvidenceEnvelope.deserialize (read app defaultResult) with
    | Error errors -> failwith (string errors)
    | Ok report ->
        let inputs = report.Inputs |> List.map (fun input -> { input with GitConversion = None })

        { report with
            Inputs = inputs
            InputDigest = EvidenceEnvelope.computeInputDigest inputs
            LoadedFiles = report.LoadedFiles |> Option.map (List.map (fun file -> { file with GitConversion = None })) }
        |> EvidenceEnvelope.withEvidenceDigest
        |> EvidenceEnvelope.serialize
        |> write app defaultResult

    validate app

let private converted area =
    let crlf = create area "eol-crlf" [ ".gitattributes", "*.js eol=crlf\n*.html text eol=crlf\n"; "index.html", withScripts [ "app.js" ]; "app.js", "window.a = 1;\nwindow.b = 2;\n" ]
    checkOutAgain crlf

    let ident = create area "ident" [ ".gitattributes", "*.js ident\n"; "index.html", withScripts [ "app.js" ]; "app.js", "// $Id$\nwindow.a = 1;\n" ]
    checkOutAgain ident

    let windows = create area "autocrlf" [ "index.html", withScripts [ "app.js" ]; "app.js", "window.a = 1;\nwindow.b = 2;\n" ]
    runShell windows "git config core.autocrlf true"
    checkOutAgain windows

    let converts = [ crlf; windows ] |> List.forall (fun app -> (read app "app.js").Contains "\r\n")

    let hidden = create area "ident-hidden" [ ".gitattributes", "*.js ident\n"; "index.html", withScripts [ "app.js" ]; "app.js", "// $Id$\nwindow.a = 1;\n" ]
    write hidden "app.js" "// $Id: \u2028window.foreign = 1;// $\nwindow.a = 1;\n"
    let hiddenRun = verify hidden

    let mixed = create area "wrong-endings" [ "index.html", withScripts [ "app.js" ]; "app.js", "window.a = 1;\nwindow.b = 2;\n" ]
    write mixed "app.js" "window.a = 1;\r\nwindow.b = 2;\r\n"
    let mixedRun = verify mixed

    [
        check "the simulated checkouts hold CRLF line endings" converts ""
        yield! passes "eol=crlf" crlf
        yield! passes "ident" ident
        yield! passes "core.autocrlf, as on Windows" windows
        check
            "evidence says which files matched only after a Git conversion"
            (loadedAt "app.js" windows |> says "checkout"
             && loadedAt "app.js" ident |> says "checkout"
             && inputNamed "blocked.json" windows |> says "checkout"
             && loadedAt "index.html" ident |> says "")
            (read windows defaultResult)
        let hiding = hidingConversion windows
        check "NEGATIVE CONTROL: evidence that hides a conversion is INVALID" (hiding.Exit = 3 && hiding.Output.Contains "Git conversion") hiding.Output
        check "NEGATIVE CONTROL: code hidden in an ident keyword is refused" (hiddenRun.Exit = 3) hiddenRun.Output
        check
            "a file that differs only in its line endings is refused with that cause"
            (mixedRun.Exit = 3 && mixedRun.Output.Contains "line endings")
            mixedRun.Output
    ]

let private largeFiles area =
    let app = create area "lfs" []
    runShell app "git lfs install --local"
    write app ".gitattributes" "*.js filter=lfs diff=lfs merge=lfs -text\n"
    write app "index.html" (withScripts [ "app.js" ])
    write app "app.js" "window.a = 1;\n"
    commit app
    runShell app "git cat-file blob HEAD:app.js | grep -q git-lfs"
    checkOutAgain app
    let clean = passes "Git LFS" app
    let isNamed = loadedAt "app.js" app |> says "lfs"
    write app "app.js" "window.foreign = 1;\n"
    let changed = verify app

    let unpulled = create area "lfs-not-pulled" []
    runShell unpulled "git lfs install --local"
    write unpulled ".gitattributes" "*.svg filter=lfs diff=lfs merge=lfs -text\n"
    write unpulled "index.html" (page |> insertBefore "</main>" """<img alt="" src="logo.svg">""")
    write unpulled "logo.svg" "<svg xmlns='http://www.w3.org/2000/svg'/>"
    commit unpulled
    runShell unpulled "rm logo.svg && GIT_LFS_SKIP_SMUDGE=1 git checkout -q -- . && grep -q git-lfs logo.svg"
    let unpulledRun = verify unpulled

    clean
    @ [ check "evidence says that a file was matched through Git LFS" isNamed ""
        check
            "NEGATIVE CONTROL: a Git LFS pointer that was not pulled is refused with that cause"
            (unpulledRun.Exit = 3 && unpulledRun.Output.Contains "git lfs pull")
            unpulledRun.Output
        check "NEGATIVE CONTROL: a changed Git LFS file is refused" (changed.Exit = 3 && changed.Output.Contains "LFS") changed.Output ]

let private links area =
    let app = create area "links" [ "index.html", withScripts [ "link.js"; "folder/app.js" ]; "real/app.js", "window.a = 1;\n" ]
    runShell app "ln -s real/app.js link.js && ln -s real folder"
    commit app
    checkOutAgain app
    let clean = passes "committed links" app
    write app "real/app.js" "window.foreign = 1;\n"
    let changed = verify app

    let leaving = create area "leaving-link" [ "index.html", withScripts [ "link.js" ] ]
    write area "elsewhere.js" "window.foreign = 1;\n"
    runShell leaving "ln -s ../elsewhere.js link.js"
    commit leaving
    let leavingRun = verify leaving

    clean
    @ [
        check "NEGATIVE CONTROL: a changed file behind a committed link is refused" (changed.Exit = 3) changed.Output
        check
            "NEGATIVE CONTROL: a committed link that leaves the repository is refused with that cause"
            (leavingRun.Exit = 3 && leavingRun.Output.Contains "leaves the repository")
            leavingRun.Output
    ]

let private submodules area =
    let library = create area "library" [ "lib.js", "window.a = 1;\n" ]
    let app = create area "with-submodule" [ "index.html", withScripts [ "vendor/lib.js" ] ]
    runShell app $"git -c protocol.file.allow=always submodule --quiet add '{library}' vendor"
    commit app
    let clean = passes "a submodule" app
    write app "vendor/lib.js" "window.foreign = 1;\n"
    let changed = verify app
    clean @ [ check "NEGATIVE CONTROL: a changed submodule file is refused" (changed.Exit = 3) changed.Output ]

let all area =
    [ converted; largeFiles; links; submodules ] |> List.collect (fun group -> group area)
