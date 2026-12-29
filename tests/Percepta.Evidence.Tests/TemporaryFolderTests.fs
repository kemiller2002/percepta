/// The private copies a run makes: how much space they take, what they are called, and what happens without that space.
module Percepta.Evidence.Tests.TemporaryFolderTests

open System
open System.IO
open System.Text.RegularExpressions
open System.Threading
open Percepta.Evidence.Tests.Workspace

let private isCopy (path: string) =
    not (List.contains (Path.GetFileName path) [ "network.json"; "probe" ])

let private copiesIn folder =
    try
        Directory.GetDirectories(folder, "percepta-run-*")
        |> Array.collect Directory.GetFiles
        |> Array.filter isCopy
        |> Array.map (fun path -> Path.GetFileName path, FileInfo(path).Length)
        |> List.ofArray
    with
    | :? IOException -> []

let private leftIn folder =
    Directory.GetDirectories(folder, "percepta-run-*") |> List.ofArray

/// Runs in its own temporary folder and reports the most space the copies took at any one time.
let private measured area app stopWhen =
    let folder = temporaryFolder area
    use child = startPerceptaWith [ "TMPDIR", folder ] app verifyArguments

    let rec sample peak names =
        let copies = copiesIn folder
        let peak = copies |> List.sumBy snd |> max peak
        let names = copies |> List.map fst |> Set.ofList |> Set.union names

        if child.HasExited then
            peak, names
        else
            stopWhen copies child
            Thread.Sleep 5
            sample peak names

    let peak, names = sample 0L Set.empty
    child.WaitForExit()
    child.ExitCode, peak, names, leftIn folder

let private never _ _ = ()

/// A sound of about 5 MB that is far longer than what the browser reads ahead.
let private sound =
    let size = 5_000_000
    use stream = new MemoryStream()
    use writer = new BinaryWriter(stream)
    let ascii (value: string) = writer.Write(Text.Encoding.ASCII.GetBytes value)
    ascii "RIFF"
    writer.Write(size + 36)
    ascii "WAVEfmt "
    writer.Write 16
    writer.Write 1s
    writer.Write 1s
    writer.Write 8000
    writer.Write 16000
    writer.Write 2s
    writer.Write 16s
    ascii "data"
    writer.Write size
    writer.Write(Array.init size byte)
    stream.ToArray()

let private seekingPage =
    page
    |> insertBefore "</body>" """<audio id="sound" aria-hidden="true" preload="auto" src="sound.wav"></audio><script>(() => {
      const set = window.__perceptaSetState; let held = false;
      window.__perceptaSetState = async state => {
        if (!held) {
          held = true;
          for (let step = 1; step <= 12; step++) {
            sound.currentTime = (step * 37 % 100) / 100 * sound.duration;
            await new Promise(done => { sound.onseeked = done; setTimeout(done, 1000); });
          }
        }
        return set(state);
      }; })();</script>"""

let private space area =
    let app = create area "seeking" [ "index.html", seekingPage ]
    File.WriteAllBytes(Path.Combine(app, "sound.wav"), sound)
    commit app
    let exit, peak, _, left = measured area app never
    let pageSize = FileInfo(Path.Combine(app, "index.html")).Length
    let once = int64 sound.Length + pageSize
    let requests = loadedAt "sound.wav" app

    let same =
        create area "same-content" [
            "index.html",
            page |> insertBefore "</head>" """<script src="a.js"></script><script src="b.js"></script><script src="a.js?again"></script><link rel="stylesheet" href="c.css">"""
            "a.js", "/* same */"
            "b.js", "/* same */"
            "c.css", "/* same */"
        ]

    let sameExit, _, sameNames, _ = measured area same never

    [
        check "a sound that is sought many times is complete" (exit = 0 && not requests.IsEmpty) $"exit {exit}"
        check "each content is copied once, however often it is asked for" (peak > 0L && peak <= once) $"{peak} bytes for {once} bytes of files"
        check "nothing is left after a run that completes" (left = []) $"{left}"
        check
            "files with the same content share a copy, but each kind of file keeps its extension"
            (sameExit = 0 && sameNames |> Set.filter (fun name -> name.EndsWith ".js" || name.EndsWith ".css") |> Set.count = 2)
            $"exit {sameExit}: {sameNames}"
    ]

let private cleaning area =
    let failing =
        create area "failing" [
            "index.html",
            page
            |> insertBefore "</head>" """<script src="app.js"></script>"""
            |> insertBefore "</body>" "<script>window.__perceptaSetState = () => { throw new Error('synthetic'); };</script>"
            "app.js", "window.app = 1;"
        ]

    let failedExit, failedPeak, _, failedLeft = measured area failing never

    let slow =
        create area "slow" [
            "index.html", page |> insertBefore "</head>" """<script src="app.js"></script>""" |> insertBefore "</body>" (holding 20000)
            "app.js", "window.app = 1;"
        ]

    let stopped =
        [ "TERM"; "INT"; "HUP" ]
        |> List.map (fun signal ->
            let mutable sent = false

            let stop (copies: (string * int64) list) (child: Diagnostics.Process) =
                if copies.Length = 2 && not sent then
                    sent <- true
                    runShell slow $"kill -{signal} {child.Id}"

            let exit, peak, _, left = measured area slow stop

            check
                $"nothing is left after a run stopped by {signal}"
                (sent && peak > 0L && exit <> 0 && left = [] && text "outcome" (report slow) = "did-not-run")
                $"sent {sent}, exit {exit}, left {left}")

    [
        check "nothing is left after a run that fails" (failedExit = 3 && failedPeak > 0L && failedLeft = []) $"exit {failedExit}, left {failedLeft}"
        yield! stopped
    ]

let private extensions area =
    let long = "long." + String('x', 240)

    let names =
        [ "plain.js"; "percent.%41js"; "two words.j s"; "accent.é"; "quote.j'\"s"; "semi.js;v=1"; long ]

    let script (name: string) = $"<script src=\"{Uri.EscapeDataString name}\"></script>"

    let app =
        create area "extensions" [
            "index.html", page |> insertBefore "</head>" (names |> List.map script |> String.concat "")
            yield! names |> List.mapi (fun index name -> name, $"window.loaded{index} = true;")
        ]

    let exit, _, copies, _ = measured area app never
    let isPlain (name: string) = Regex.IsMatch(name, @"^[0-9a-f]+(\.[A-Za-z0-9]{1,16})?$")

    [
        check
            "files with unusual extensions load and are complete"
            (exit = 0 && names |> List.forall (fun name -> loadedAt name app |> List.exists (fun file -> text "outcome" file = "loaded")))
            ($"exit {exit} " + read app defaultResult)
        check "a copy's extension holds only letters and digits" (copies.Count > 0 && copies |> Set.forall isPlain) $"{copies}"
    ]

let private unusable area =
    let app = create area "no-temporary-folder" []
    let large = create area "full-temporary-folder" [ "index.html", page |> insertBefore "</head>" """<script src="large.js"></script>"""; "large.js", "//" + String('x', 60_000_000) ]
    let passed directory = percepta directory verifyArguments |> _.Exit = 0
    let file = Path.Combine(area, "a-file")
    write area "a-file" ""

    let saysSo directory (run: CommandResult) (cause: string) =
        run.Exit = 3
        && text "outcome" (report directory) = "did-not-run"
        && (text "reason" (report directory)).Contains "temporary folder"
        && (text "reason" (report directory)).Contains cause
        && run.Output.Contains "temporary folder"
        && run.Output.Contains "TMPDIR"
        && not (run.Output.Contains "Unhandled")

    let attempts =
        [ "is missing", Path.Combine(area, "nowhere"); "is a file", file; "is not writable", "/sys" ]
        |> List.map (fun (name, folder) ->
            let before = passed app
            let run = perceptaWith [ "TMPDIR", folder ] app verifyArguments

            check
                $"a temporary folder that {name} stops the run with a clear message and leaves no old pass"
                (before && saysSo app run folder)
                $"exit {run.Exit}: {run.Output}")

    // A limit on the size of a file stops the copy half way, as a full disk does.
    let before = passed large
    let folder = temporaryFolder area
    let arguments = verifyArguments |> String.concat " "

    let full =
        runResult large $"trap '' XFSZ; ulimit -f 40000; TMPDIR='{folder}' DOTNET_EnableWriteXorExecute=0 exec dotnet '{cliPath}' {arguments}"

    [
        yield! attempts
        check
            "a temporary folder that cannot hold a copy stops the run with a clear message and leaves no old pass"
            (before && saysSo large full "large.js")
            $"exit {full.Exit}: {full.Output}"
        check "a copy that did not fit is not left behind" (leftIn folder = []) $"{leftIn folder}"
    ]

let all area =
    [ space; cleaning; extensions; unusable ] |> List.collect (fun group -> group area)
