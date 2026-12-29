/// Synthetic consumer repositories, and the `percepta` command run against them as a separate process.
module Percepta.Evidence.Tests.Workspace

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

type CommandResult = { Exit: int; Output: string }

type Check = { Name: string; Passed: bool; Detail: string }

let check name passed detail =
    { Name = name; Passed = passed; Detail = detail }

let repositoryRoot =
    let rec up (directory: DirectoryInfo) =
        if Directory.Exists(Path.Combine(directory.FullName, "tests", "fixtures", "indy-init")) then
            directory.FullName
        elif isNull directory.Parent then
            failwith "Repository root not found."
        else
            up directory.Parent

    up (DirectoryInfo(AppContext.BaseDirectory))

let private buildConfiguration =
    DirectoryInfo(AppContext.BaseDirectory).Parent.Name

/// PERCEPTA_CLI selects another build of the command, for example an older one.
let cliPath =
    Environment.GetEnvironmentVariable "PERCEPTA_CLI"
    |> Option.ofObj
    |> Option.defaultValue (
        Path.Combine(repositoryRoot, "src", "Percepta.Cli", "bin", buildConfiguration, "net8.0", "Percepta.Cli.dll")
    )

let private startInfo directory (program: string) arguments environment =
    let start =
        ProcessStartInfo(
            program,
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        )

    arguments |> List.iter start.ArgumentList.Add

    // The settings of the person or machine running the tests, such as commit signing, stay out.
    for scope in [ "GIT_CONFIG_GLOBAL"; "GIT_CONFIG_SYSTEM" ] do
        start.Environment[scope] <- "/dev/null"

    environment |> List.iter (fun (name: string, value: string) -> start.Environment[name] <- value)
    start

let private run directory program arguments environment =
    use child = Process.Start(startInfo directory program arguments environment)
    let output = child.StandardOutput.ReadToEndAsync()
    let error = child.StandardError.ReadToEndAsync()
    child.WaitForExit()
    { Exit = child.ExitCode; Output = output.Result + error.Result }

let private git directory arguments =
    let result = run directory "git" arguments []

    if result.Exit <> 0 then
        failwith $"git failed: {result.Output}"

/// Runs a shell command in a synthetic repository, for what .NET cannot express.
let runResult directory command =
    run directory "bash" [ "-c"; command ] []

let runShell directory command =
    let result = runResult directory command

    if result.Exit <> 0 then
        failwith $"'{command}' failed: {result.Output}"

let write directory (name: string) (text: string) =
    let path = Path.Combine(directory, name)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let commit directory =
    git directory [ "add"; "-A" ]
    git directory [ "commit"; "-qm"; "synthetic change" ]

let fixtureText name =
    File.ReadAllText(Path.Combine(repositoryRoot, "tests", "fixtures", "indy-init", name))

let page = fixtureText "index.html"

let insertBefore (marker: string) (added: string) (text: string) =
    if not (text.Contains marker) then
        failwith $"Marker not found: {marker}"

    text.Replace(marker, added + marker)

let contractPath = ".percepta/contracts/indy-init-investigation-workspace.json"
let defaultResult = ".percepta/evidence/investigation-workspace.evidence.json"

/// A committed repository holding the canonical contract, page and state fixtures, plus the given files.
let create (area: string) (name: string) (files: (string * string) list) =
    let directory = Path.Combine(area, name)
    let copied = File.ReadAllText(Path.Combine(repositoryRoot, contractPath))
    write directory contractPath copied
    [ "blocked.json"; "legal.json" ] |> List.iter (fun file -> write directory file (fixtureText file))
    write directory "index.html" page
    write directory ".gitignore" ".percepta/evidence/\n.percepta/baselines/\n"
    files |> List.iter (fun (file, text) -> write directory file text)

    [
        [ "init"; "-q" ]
        [ "config"; "user.name"; "synthetic" ]
        [ "config"; "user.email"; "synthetic@example.invalid" ]
        [ "remote"; "add"; "origin"; "https://example.invalid/synthetic/app.git" ]
    ]
    |> List.iter (git directory)

    commit directory
    directory

let perceptaWith environment directory arguments =
    run directory "dotnet" (cliPath :: arguments) environment

let percepta directory arguments = perceptaWith [] directory arguments

let verifyArguments =
    [ "verify"; "--contract"; contractPath; "--url"; "index.html"; "--fixture"; "blocked.json"; "--fixture"; "legal.json" ]

let verify directory = percepta directory verifyArguments

let startPerceptaWith environment directory arguments =
    Process.Start(startInfo directory "dotnet" (cliPath :: arguments) environment)

let startPercepta directory arguments =
    startPerceptaWith [] directory arguments

/// Waits for something a running command does. Gives up after 20 seconds or when the command ends.
let waitFor (child: Process) condition =
    let deadline = DateTime.UtcNow.AddSeconds 20.0

    while not (condition ()) && not child.HasExited && DateTime.UtcNow < deadline do
        Thread.Sleep 10

/// A new temporary folder for one command, so that its private files can be seen from outside.
let temporaryFolder area =
    Directory.CreateDirectory(Path.Combine(area, "tmp-" + Guid.NewGuid().ToString "N")).FullName

/// Starts a verification of the default page, and a function that waits until its script was read.
let startWatched area directory =
    let folder = temporaryFolder area
    let child = startPerceptaWith [ "TMPDIR", folder ] directory verifyArguments

    child,
    (fun () ->
        waitFor child (fun () ->
            Directory.GetDirectories(folder, "percepta-*")
            |> Array.exists (fun kept -> Directory.GetFiles(kept, "*.js").Length > 0)))

/// Validates against metadata taken from the same build, so only the evidence itself can be at fault.
let validate directory =
    let trusted = Path.Combine(directory, ".percepta", "evidence", "trusted.json")
    percepta directory [ "artifact-metadata"; "--out"; trusted ] |> ignore

    percepta directory [
        "validate-evidence"
        "--evidence"
        defaultResult
        "--source-root"
        "."
        "--trusted-artifact-metadata"
        trusted
    ]

/// Holds the page's first state for a while, so that something can happen during the run.
let holding (milliseconds: int) =
    """<script>(() => { const set = window.__perceptaSetState; let held = false;
      window.__perceptaSetState = async state => { if (!held) { held = true; await new Promise(done => setTimeout(done, HOLD)); } return set(state); }; })();</script>"""
        .Replace("HOLD", string milliseconds)

let read directory (name: string) =
    let path = Path.Combine(directory, name)
    if File.Exists path then File.ReadAllText path else "{}"

let report directory =
    JsonNode.Parse(read directory defaultResult)

let text (name: string) (node: JsonNode) =
    match node[name] with
    | null -> ""
    | value -> value.ToString()

let loadedFiles directory =
    match (report directory)["loadedFiles"] with
    | null -> []
    | files -> files.AsArray() |> Seq.toList

let loadedAt location directory =
    loadedFiles directory |> List.filter (fun file -> text "location" file = location)

let sha256Of directory (name: string) =
    File.ReadAllBytes(Path.Combine(directory, name))
    |> SHA256.HashData
    |> Convert.ToHexString
    |> _.ToLowerInvariant()

let supersededFiles directory =
    let evidence = Path.Combine(directory, ".percepta", "evidence")

    if Directory.Exists evidence then
        Directory.GetFiles(evidence, "*superseded*") |> Array.toList
    else
        []

let publishedEvidence () =
    File.ReadAllText(Path.Combine(repositoryRoot, "tests", "fixtures", "evidence", "contract-1.0.0.json"))

/// Answers every request on a local port. `/moved` redirects; `/never` is left open.
let startServer () =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()

    let answer (client: TcpClient) =
        task {
            use client = client
            let stream = client.GetStream()
            let buffer = Array.zeroCreate<byte> 8192
            let! count = stream.ReadAsync(buffer, 0, buffer.Length)
            let request = Encoding.ASCII.GetString(buffer, 0, count)

            let response =
                if request.StartsWith "GET /moved" then
                    "HTTP/1.1 302 Found\r\nLocation: /arrived.js?key=TOKEN-REDIRECT\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                else
                    "HTTP/1.1 200 OK\r\nContent-Type: text/javascript\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: 13\r\nConnection: close\r\n\r\nwindow.r = 1;"

            if request.StartsWith "GET /never" then
                do! Task.Delay 60000
            else
                do! stream.WriteAsync(Encoding.ASCII.GetBytes response, 0, response.Length)
        }

    let rec accept () : Task =
        task {
            let! client = listener.AcceptTcpClientAsync()
            answer client |> ignore
            return! accept ()
        }

    accept () |> ignore
    (listener.LocalEndpoint :?> IPEndPoint).Port
