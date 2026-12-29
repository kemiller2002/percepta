open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Percepta.Core
open Percepta.Core.Compilation
open Percepta.Core.Evidence
open Percepta.Core.EvidenceEnvelope
open Percepta.Adapter.Playwright
open Percepta.Cli
open Percepta.Cli.EvidenceRuntime
open Aegis

/// An unexpected fault, told without secrets. `Result` is the file that holds the reason, when there is one.
exception ReportedFault of reason: string * result: string option with
    override this.Message = this.reason

module Cli =

    let screenId (ScreenId value) = value
    let verificationId (VerificationId value) = value

    let rec tryOption name args =
        match args with
        | key :: value :: _ when key = name -> Some value
        | _ :: tail -> tryOption name tail
        | [] -> None

    let allOptions name args =
        let rec loop remaining values =
            match remaining with
            | key :: value :: tail when key = name -> loop tail (value :: values)
            | _ :: tail -> loop tail values
            | [] -> List.rev values

        loop args []

    let hasFlag name args =
        args |> List.exists ((=) name)

    let findRepositoryRoot startDirectory =
        let rec loop (directory: DirectoryInfo) =
            let contracts = Path.Combine(directory.FullName, ".percepta", "contracts")

            if Directory.Exists contracts || Directory.Exists(Path.Combine(directory.FullName, ".git")) then
                directory.FullName
            elif isNull directory.Parent then
                startDirectory
            else
                loop directory.Parent

        loop (DirectoryInfo(Path.GetFullPath(startDirectory)))

    let discoverContracts root =
        let directory = Path.Combine(root, ".percepta", "contracts")

        if Directory.Exists directory then
            Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            |> Array.sort
            |> Array.toList
        else
            []

    let loadContract path =
        let text = File.ReadAllText(path)

        match ContractSerialization.deserialize text with
        | Error errors -> Error errors
        | Ok contract ->
            match Validation.validate contract with
            | [] -> Ok contract
            | issues ->
                issues
                |> List.map (fun issue -> $"Contract validation: {issue}")
                |> Error

    let resolveSingleContract root args =
        match tryOption "--contract" args with
        | Some path ->
            let full =
                if Path.IsPathRooted path then path else Path.GetFullPath(Path.Combine(root, path))

            Ok full
        | None ->
            match discoverContracts root with
            | [ path ] -> Ok path
            | [] -> Error "No Percepta contracts were found under .percepta/contracts."
            | many ->
                Error($"Multiple Percepta contracts were found ({many.Length}); pass --contract explicitly.")

    let private ensureDirectoryForFile (path: string) =
        let directory = Path.GetDirectoryName(path)

        if not (String.IsNullOrWhiteSpace directory) then
            Directory.CreateDirectory(directory) |> ignore

    let private writeVerificationPlan path (compiled: CompiledScreenContract) =
        ensureDirectoryForFile path
        use stream = File.Create(path)
        use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
        writer.WriteStartObject()
        writer.WriteNumber("schemaVersion", 1)
        writer.WriteString("screen", screenId compiled.Contract.Id)
        writer.WritePropertyName("obligations")
        writer.WriteStartArray()

        for obligation in compiled.VerificationPlan do
            writer.WriteStartObject()
            writer.WriteString("id", verificationId obligation.Id)
            writer.WriteString("kind", Compilation.evidenceKindName obligation.Kind)
            writer.WriteString("description", obligation.Description)
            writer.WriteBoolean("required", obligation.Required)
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.Flush()

    let compileContract outputRoot contract =
        match Compilation.compile contract with
        | Error issues ->
            Error(issues |> List.map string)
        | Ok compiled ->
            let screen = screenId contract.Id
            let directory = Path.Combine(outputRoot, screen)
            Directory.CreateDirectory(directory) |> ignore
            File.WriteAllText(Path.Combine(directory, "agent-guidance.md"), compiled.AgentGuidance + Environment.NewLine)
            File.WriteAllText(Path.Combine(directory, "normalized-contract.json"), ContractSerialization.serialize contract)
            writeVerificationPlan (Path.Combine(directory, "verification-plan.json")) compiled
            Ok directory

    let private statusName =
        function
        | Passed -> "Passed", None
        | Failed reason -> "Failed", Some reason
        | Unavailable reason -> "Unavailable", Some reason
        | NotApplicable reason -> "NotApplicable", Some reason
        | AcceptedDeviation reason -> "AcceptedDeviation", Some reason

    let private contractHash contract =
        let bytes = Encoding.UTF8.GetBytes(ContractSerialization.serialize contract)
        SHA256.HashData(bytes)
        |> Convert.ToHexString
        |> fun value -> value.ToLowerInvariant()

    type private ExternalReview =
        {
            Status: VerificationStatus
            Summary: string
            References: string list
        }

    /// A review comes from outside and can quote addresses. The summary says when something was left out.
    let private withoutAddressSecrets review =
        let isAddress (reference: string) = reference.Contains ':' || reference.Contains '?'
        let shown = review.References |> List.map (fun reference -> if isAddress reference then Addresses.withoutSecrets reference else reference)
        let summary = Addresses.hideSecrets review.Summary

        {
            Status =
                match review.Status with
                | Failed reason -> Failed(Addresses.hideSecrets reason)
                | Unavailable reason -> Unavailable(Addresses.hideSecrets reason)
                | AcceptedDeviation reason -> AcceptedDeviation(Addresses.hideSecrets reason)
                | status -> status
            Summary = Addresses.withNote (shown <> review.References) summary
            References = shown
        }

    let private readExternalReview path =
        try
            use document = JsonDocument.Parse(File.ReadAllText(path))
            let root = document.RootElement

            let mutable statusElement = Unchecked.defaultof<JsonElement>
            let status =
                if root.TryGetProperty("status", &statusElement) && statusElement.ValueKind = JsonValueKind.String then
                    match statusElement.GetString().Trim().ToLowerInvariant() with
                    | "passed" -> Passed
                    | "failed" ->
                        let mutable reason = Unchecked.defaultof<JsonElement>

                        if root.TryGetProperty("reason", &reason) && reason.ValueKind = JsonValueKind.String then
                            Failed(reason.GetString())
                        else
                            Failed "External semantic review failed without a reason."
                    | "unavailable" ->
                        let mutable reason = Unchecked.defaultof<JsonElement>

                        if root.TryGetProperty("reason", &reason) && reason.ValueKind = JsonValueKind.String then
                            Unavailable(reason.GetString())
                        else
                            Unavailable "External semantic review unavailable."
                    | "notapplicable"
                    | "not-applicable" ->
                        NotApplicable "External semantic review marked not applicable."
                    | "accepteddeviation"
                    | "accepted-deviation" ->
                        let mutable reason = Unchecked.defaultof<JsonElement>

                        if root.TryGetProperty("reason", &reason) && reason.ValueKind = JsonValueKind.String then
                            AcceptedDeviation(reason.GetString())
                        else
                            AcceptedDeviation "External semantic review deviation accepted."
                    | other -> Unavailable($"Unknown external semantic review status '{other}'.")
                else
                    Unavailable "External semantic review is missing a status."

            let summary =
                let mutable element = Unchecked.defaultof<JsonElement>

                if root.TryGetProperty("summary", &element) && element.ValueKind = JsonValueKind.String then
                    element.GetString()
                else
                    "External semantic visual review."

            let references =
                let mutable element = Unchecked.defaultof<JsonElement>

                if root.TryGetProperty("evidenceReferences", &element) && element.ValueKind = JsonValueKind.Array then
                    element.EnumerateArray()
                    |> Seq.choose (fun item ->
                        if item.ValueKind = JsonValueKind.String then Some(item.GetString()) else None)
                    |> Seq.toList
                else
                    [ path ]

            {
                Status = status
                Summary = summary
                References = references
            }
            |> withoutAddressSecrets
        with ex ->
            {
                Status = Unavailable($"Could not read external semantic review: {ex.Message}")
                Summary = "External semantic visual review could not be loaded."
                References = [ path ]
            }

    let private toEvidenceRecord (requirement: EvidenceRequirement) (source: string) (status: VerificationStatus) (summary: string) (references: string list) : EvidenceRecord =
        {
            Requirement = requirement.Id
            Kind = requirement.Kind
            Required = requirement.Required
            Status = status
            Summary = summary
            EvidenceReferences = references
            Source = source
        }

    let compileCommand root args =
        let outputRoot =
            tryOption "--out" args
            |> Option.map (fun value -> if Path.IsPathRooted value then value else Path.Combine(root, value))
            |> Option.defaultValue (Path.Combine(root, "artifacts", "percepta"))

        let paths =
            match tryOption "--contract" args with
            | Some path ->
                [ if Path.IsPathRooted path then path else Path.Combine(root, path) ]
            | None -> discoverContracts root

        if List.isEmpty paths then
            eprintfn "No Percepta contracts found."
            2
        else
            let mutable failed = false

            for path in paths do
                match loadContract path with
                | Error errors ->
                    failed <- true
                    eprintfn "Contract %s is invalid:" path

                    for error in errors do
                        eprintfn "  %s" error
                | Ok contract ->
                    match compileContract outputRoot contract with
                    | Error errors ->
                        failed <- true

                        for error in errors do
                            eprintfn "  %s" error
                    | Ok directory ->
                        printfn "Compiled %s -> %s" (screenId contract.Id) directory

            if failed then 2 else 0

    /// Why a verification produced no evidence. Exit code 2 is invalid input; 3 is a run that stopped.
    type private Stop =
        {
            ExitCode: int
            Reasons: string list
            Records: EvidenceRecord list
        }

    let private invalidInput reasons =
        Error { ExitCode = 2; Reasons = reasons; Records = [] }

    let private resolveFrom root (path: string) =
        if Path.IsPathRooted path then path else Path.Combine(root, path)

    let private resolveAbsolute root (path: string) =
        if Path.IsPathRooted path then path else Path.GetFullPath(Path.Combine(root, path))

    let private loadExistingContract path =
        if File.Exists path then
            loadContract path
        else
            Error [ $"Contract not found: {path}" ]

    let private unreadableFixture path =
        try
            use document = JsonDocument.Parse(File.ReadAllText path)

            if document.RootElement.ValueKind = JsonValueKind.Object then
                None
            else
                Some $"State fixture is not a JSON object: {path}"
        with :? JsonException as ex ->
            Some $"State fixture is not valid JSON: {path}: {ex.Message}"

    let private recordForRequirement contractPath semanticReview (adapterResults: BrowserVerification.AdapterEvidence list) (requirement: EvidenceRequirement) =
        match requirement.Kind with
        | ContractValidation ->
            toEvidenceRecord
                requirement
                "percepta-core"
                Passed
                "Typed contract parsed and validated successfully."
                [ contractPath ]
        | SemanticVisualReview ->
            match semanticReview with
            | Some review ->
                toEvidenceRecord requirement "external-semantic-review" review.Status review.Summary review.References
            | None ->
                toEvidenceRecord
                    requirement
                    "external-semantic-review"
                    (Unavailable "No semantic visual review evidence was supplied.")
                    "Semantic visual review is supporting evidence and was not supplied."
                    []
        | kind ->
            match adapterResults |> List.tryFind (fun result -> result.Kind = kind) with
            | Some result ->
                toEvidenceRecord requirement "playwright" result.Status result.Summary result.EvidenceReferences
            | None ->
                toEvidenceRecord
                    requirement
                    "percepta"
                    (Unavailable $"No adapter produced evidence for {Compilation.evidenceKindName kind}.")
                    "Required verification adapter evidence is unavailable."
                    []

    /// Runs one verification. An Error means that there is no evidence, and says why.
    let private runVerification root args runId contractPath (contract: ScreenContract) target =
        task {
            let screen = screenId contract.Id
            let fixtures = allOptions "--fixture" args |> List.map (resolveFrom root)
            let evidenceRoot = Path.Combine(root, ".percepta", "evidence", screen)

            let screenshots =
                tryOption "--screenshots" args
                |> Option.map (resolveFrom root)
                |> Option.defaultValue (Path.Combine(evidenceRoot, "screenshots"))

            let baselines =
                tryOption "--baselines" args
                |> Option.map (resolveFrom root)
                |> Option.defaultValue (Path.Combine(root, ".percepta", "baselines", screen))

            let url =
                if Uri.IsWellFormedUriString(target, UriKind.Absolute) then
                    target
                else
                    Path.Combine(root, target)

            let semanticReviewPath = tryOption "--semantic-review" args |> Option.map (resolveFrom root)
            let semanticReview = semanticReviewPath |> Option.map readExternalReview

            let options: BrowserVerification.Options =
                {
                    Url = url
                    StateFixturePaths = fixtures
                    ScreenshotDirectory = screenshots
                    BaselineDirectory = baselines
                    UpdateBaselines = hasFlag "--update-baselines" args
                }

            match sourceIdentity root, artifactMetadata () with
            | Error error, _
            | _, Error error -> return invalidInput [ error ]
            | Ok(sourceRoot, repository, sourceRevision), Ok artifactMetadata ->
                let prepared =
                    collectInputs
                        sourceRoot
                        sourceRevision
                        contractPath
                        url
                        fixtures
                        semanticReviewPath
                        // Updating replaces the baselines without comparing them, so they are not inputs.
                        (if options.UpdateBaselines then None else Some baselines)
                    |> Result.bind (fun inputs ->
                        relativePath sourceRoot contractPath
                        |> Result.map (fun contractReference -> inputs, contractReference))

                match prepared, prepared |> Result.map (fun _ -> List.choose unreadableFixture fixtures) with
                | Error error, _ -> return invalidInput [ error ]
                | _, Ok(_ :: _ as problems) -> return invalidInput problems
                | Ok(inputs, contractReference), _ ->
                    let! run = BrowserVerification.verifyRecorded options contract

                    let records =
                        contract.EvidenceRequirements
                        |> List.map (recordForRequirement contractPath semanticReview run.Evidence)

                    let stopped reason =
                        Error { ExitCode = 3; Reasons = [ reason ]; Records = records }

                    match run.StoppedEarly with
                    | Some reason -> return stopped $"The browser checks could not start or finish: {reason}"
                    | None ->
                        return
                            createReport
                                sourceRoot
                                repository
                                sourceRevision
                                screen
                                runId
                                (DateTimeOffset.UtcNow.ToString("O"))
                                contract.Id
                                inputs
                                (identifyLoadedFiles sourceRoot sourceRevision run.LoadedFiles)
                                {
                                    ContractReference = contractReference
                                    ContractSha256 = contractHash contract
                                    UpdateBaselines = options.UpdateBaselines
                                }
                                artifactMetadata.Artifact
                                artifactMetadata.Dependencies
                                records
                                (evidenceReferences sourceRoot sourceRevision inputs records)
                            |> Result.mapError (fun error -> { ExitCode = 3; Reasons = [ error ]; Records = records })
        }

    let private jsonText path (names: string list) =
        try
            use document = JsonDocument.Parse(File.ReadAllText path)

            let value =
                (Some document.RootElement, names)
                ||> List.fold (fun element (name: string) ->
                    element
                    |> Option.filter (fun value -> value.ValueKind = JsonValueKind.Object)
                    |> Option.bind (fun value ->
                        match value.TryGetProperty name with
                        | true, found -> Some found
                        | _ -> None))

            value
            |> Option.filter (fun value -> value.ValueKind = JsonValueKind.String)
            |> Option.map _.GetString()
        with
        | :? JsonException
        | :? IOException -> None

    let private evidenceDirectory root = Path.Combine(root, ".percepta", "evidence")

    /// Where this run's result belongs. The contract may be unreadable: then the result that names it is used.
    let private resultPath root args contractPath =
        let isFileName (name: string) = name <> "" && Path.GetFileName name = name

        let fromScreen path =
            jsonText path [ "screen" ]
            |> Option.filter isFileName
            |> Option.map (fun screen -> Path.Combine(evidenceDirectory root, $"{screen}.evidence.json"))

        // The reference is relative to the Git repository, which can stand above the project.
        let bases = root :: (Percepta.Cli.GitSource.topLevel root |> Result.toOption |> Option.toList)

        let fromEarlierResult path =
            if Directory.Exists(evidenceDirectory root) then
                Directory.GetFiles(evidenceDirectory root, "*.evidence.json")
                |> Array.tryFind (fun file ->
                    jsonText file [ "configuration"; "contractReference" ]
                    |> Option.exists (fun reference ->
                        bases |> List.exists (fun from -> Path.GetFullPath(resolveFrom from reference) = Path.GetFullPath path)))
            else
                None

        tryOption "--out" args
        |> Option.map (resolveFrom root)
        |> Option.orElseWith (fun () -> contractPath |> Option.bind fromScreen)
        |> Option.orElseWith (fun () -> contractPath |> Option.bind fromEarlierResult)

    let private lastAttemptPath root = Path.Combine(evidenceDirectory root, "last-attempt.json")

    /// Holds the result path against other runs on this machine. Error means that another run has it.
    /// Where no lock can be made, the run id in the file still protects a newer result.
    let private claim (path: string) : Result<IDisposable option, unit> =
        let name = Path.GetFullPath path |> System.Text.Encoding.UTF8.GetBytes |> EvidenceEnvelope.sha256Bytes
        let lockPath = Path.Combine(Path.GetTempPath(), $"percepta-{name.Substring(0, 32)}.lock")

        try
            let held =
                new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)

            Ok(Some held)
        with
        | :? UnauthorizedAccessException -> Ok None
        | :? IOException when File.Exists lockPath -> Error()
        | :? IOException -> Ok None

    /// Replaces whatever stands at the result path before the run starts, runs, and writes what happened.
    /// `run` gets a function that writes the final result; it answers false when a newer run owns the file.
    /// `run` returns an exit code, or the reasons there is no result; `write` states those reasons.
    let private replacingResult
        path
        (runId: string)
        (write: string -> RunResult.Superseded option -> string -> 'a -> unit)
        (nothingYet: 'a)
        (hide: string -> string)
        (run: ((string -> unit) -> bool) -> Task<Result<int, int * string list * 'a>>)
        =
        let refuse (reason: string) =
            eprintfn "DID NOT RUN: %s" reason
            2

        let replaced =
            "A newer run has replaced the result, so this run did not write its own. This run's outcome is not recorded."

        let writeIfOurs (writeResult: string -> unit) =
            match path with
            | Some path when RunResult.runIdOf path = Some runId ->
                writeResult path
                true
            | Some path ->
                eprintfn "%s" (if (RunResult.runIdOf path).IsSome then replaced else $"The result file is missing or incomplete, so this run's outcome is not recorded: {path}. The disk may be full.")
                false
            | None -> false

        let record superseded reason details =
            writeIfOurs (fun path -> write path superseded reason details)

        /// Records the fault, then raises it without secrets. Aegis reports this kind of exception, but
        /// lets one that looks like a defect end the process.
        let fail superseded (ex: exn) : int =
            let reason = hide ex.Message
            let isRecorded = record superseded $"An unexpected fault stopped the run: {reason}" nothingYet
            raise (ReportedFault($"{ex.GetType().Name}: {reason}", (if isRecorded then path else None)))

        let start superseded =
            task {
                try
                    match! run writeIfOurs with
                    | Ok exitCode -> return exitCode
                    | Error(exitCode, reasons, details) ->
                        let reasons = List.map hide reasons

                        if path.IsSome then
                            record superseded (String.concat " | " reasons) details |> ignore

                        for reason in reasons do
                            eprintfn "DID NOT RUN: %s" reason

                        match path with
                        | Some path -> printfn "Result: %s" path
                        | None -> eprintfn "No result file was written, because the screen is not known. Pass --out."

                        return exitCode
                with ex ->
                    return fail superseded ex
            }

        /// Moves the earlier result aside and puts the placeholder in its place.
        let prepare path =
            try
                let superseded = RunResult.supersede path
                write path superseded "The run started but did not finish." nothingYet
                Ok superseded
            with
            | :? IOException
            | :? UnauthorizedAccessException as ex ->
                Error
                    $"The earlier result cannot be moved aside or replaced: {path} ({ex.Message}). If a result stands there, it is from an earlier run, not from this one. Nothing was run."

        task {
            match path with
            | None -> return! start None
            | Some path ->
                match claim path with
                | Error() ->
                    return
                        refuse
                            $"Another run is writing the same result: {path}. Wait for it to end, or pass another --out. Nothing was run."
                | Ok held ->
                    use _ = held |> Option.toObj

                    match prepare path with
                    | Error reason -> return refuse reason
                    | Ok superseded ->
                        superseded
                        |> Option.iter (fun kept ->
                            printfn "Earlier result kept: %s" (Path.Combine(Path.GetDirectoryName(Path.GetFullPath path), kept.File)))

                        return! start superseded
        }

    let private printReport output (report: EvidenceReport) =
        for result in report.EvaluationResults do
            let status, _ = statusName result.Status
            let marker = if result.Required then "*" else " "
            printfn "%s %-24s %-18s %s" marker (verificationId result.Requirement) status result.Summary

        for file in defaultArg report.LoadedFiles [] |> List.filter (_.BoundToSource >> not) do
            printfn "NOT IN COMMIT: %s" (LoadedFiles.describeUnbound file)

        let converted =
            [
                yield! report.Inputs |> List.choose (fun input -> input.GitConversion |> Option.map (fun how -> input.Path, how))
                yield!
                    defaultArg report.LoadedFiles []
                    |> List.choose (fun file -> file.GitConversion |> Option.map (fun how -> file.Location, how))
            ]

        for path, how in List.distinct converted do
            printfn "Matches the commit after a Git conversion (%s): %s" how path

        if report.Repository = RemoteAddress.Unrecognised then
            printfn "NOTE: %s This evidence names no repository, so it will never validate. %s" RemoteAddress.Unrecognised RemoteAddress.Advice

        printfn "Evidence: %s" output
        printfn "Evidence digest: %s" report.EvidenceDigest
        printfn "Complete: %b" (report.Outcome = Satisfied)

    let verifyCommand root args =
        let contractPath = resolveSingleContract root args
        let output = resultPath root args (Result.toOption contractPath)
        let runId = Guid.NewGuid().ToString "D"

        let hide = TypedAddress.hide root args

        let writeDidNotRun path superseded reason records =
            let screen = contractPath |> Result.toOption |> Option.bind (fun path -> jsonText path [ "screen" ])
            RunResult.writeDidNotRun path superseded reason (RunResult.evidenceFields runId screen DateTimeOffset.UtcNow records)

        let prepare () =
            contractPath
            |> Result.mapError List.singleton
            |> Result.bind (fun path ->
                loadExistingContract path
                |> Result.bind (fun contract ->
                    match Compilation.compile contract, tryOption "--url" args with
                    | Error issues, _ -> Error(issues |> List.map string)
                    | _, None -> Error [ "verify requires --url <rendered-page-url-or-file>." ]
                    | Ok _, Some target -> Ok(path, contract, target)))

        /// Without a result path, `status` still has to learn that the last attempt did not run.
        let noteUnattributed reasons =
            if output.IsNone && Directory.Exists(Path.Combine(root, ".percepta")) then
                writeDidNotRun (lastAttemptPath root) None (String.concat " | " reasons) []

        if output.IsSome && File.Exists(lastAttemptPath root) then
            File.Delete(lastAttemptPath root)

        replacingResult output runId writeDidNotRun [] hide (fun writeResult ->
            task {
                let! result =
                    match prepare () with
                    | Error reasons -> Task.FromResult(invalidInput reasons)
                    | Ok(path, contract, target) -> runVerification root args runId path contract target

                match result, output with
                | Error stop, _ ->
                    noteUnattributed (List.map hide stop.Reasons)
                    return Error(stop.ExitCode, stop.Reasons, stop.Records)
                | Ok _, None -> return Error(2, [ "The result has no path. Pass --out." ], [])
                | Ok report, Some path ->
                    let isWritten = writeResult (fun path -> File.WriteAllText(path, EvidenceEnvelope.serialize report))

                    if isWritten then
                        printReport path report

                    return Ok(if isWritten && report.Outcome = Satisfied then 0 else 3)
            })

    /// Maps adapter evidence onto a contract's declared evidence requirements (no semantic review is
    /// supplied in an application run, so that evidence is Unavailable, never assumed).
    let private recordsFor (contract: ScreenContract) contractPath (adapterResults: BrowserVerification.AdapterEvidence list) =
        contract.EvidenceRequirements
        |> List.map (fun requirement ->
            match requirement.Kind with
            | ContractValidation ->
                toEvidenceRecord requirement "percepta-core" Passed "Typed contract parsed and validated successfully." [ contractPath ]
            | SemanticVisualReview ->
                toEvidenceRecord
                    requirement
                    "external-semantic-review"
                    (Unavailable "No semantic visual review evidence was supplied.")
                    "Semantic visual review is not part of an application run."
                    []
            | kind ->
                match adapterResults |> List.tryFind (fun result -> result.Kind = kind) with
                | Some result -> toEvidenceRecord requirement "playwright" result.Status result.Summary result.EvidenceReferences
                | None ->
                    toEvidenceRecord
                        requirement
                        "percepta"
                        (Unavailable $"No adapter produced evidence for {Compilation.evidenceKindName kind}.")
                        "Required verification adapter evidence is unavailable."
                        [])

    type private ScreenRun =
        {
            ContractScreen: string
            ContractPath: string
            Verdict: Binding.ScreenVerdict
            AppScreen: string option
            Url: string option
            Records: EvidenceRecord list
        }

    /// Writes an address without its secrets, and names the parts that were left out.
    let private writeAddress (writer: Utf8JsonWriter) folder (name: string) (address: string) =
        // The name of a folder has no query, whatever it looks like.
        let known = match folder with Some (path: string) when address.StartsWith(path, StringComparison.Ordinal) -> path | _ -> ""
        let rest = address.Substring known.Length
        writer.WriteString(name, known + (if rest = "" then "" else Addresses.withoutSecrets rest))

        match Addresses.leftOutOf rest with
        | [] -> ()
        | parts ->
            writer.WriteStartArray(name + "LeftOut")
            parts |> List.iter writer.WriteStringValue
            writer.WriteEndArray()

    type private ApplicationAddress = { Url: string; IsFolder: bool }

    /// The address that `--base-url` stands for: a web address, or a folder. Anything else is a mistake.
    let private applicationAddress (typed: string) =
        let withSlash (address: string) =
            if address.EndsWith("/", StringComparison.Ordinal) then address else address + "/"

        let isOnDisk path = Directory.Exists path || File.Exists path

        match Uri.TryCreate(typed, UriKind.Absolute) with
        | _ when isOnDisk typed -> Ok { Url = withSlash (Uri(Path.GetFullPath typed)).AbsoluteUri; IsFolder = true }
        | true, uri when uri.IsFile && not (isOnDisk uri.LocalPath) -> Error $"--base-url names no existing folder: '{typed}'"
        | true, uri when uri.IsFile -> Ok { Url = withSlash uri.AbsoluteUri; IsFolder = uri.Query = "" && uri.Fragment = "" }
        | true, uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps -> Ok { Url = withSlash uri.AbsoluteUri; IsFolder = false }
        | _ -> Error $"--base-url is neither a web address that starts with http:// or https:// nor an existing folder: '{typed}'"

    let private writeApplicationReport (path: string) (runId: string) (application: string) (address: ApplicationAddress) allowNotApplicable (orphans: string list) complete (runs: ScreenRun list) =
        ensureDirectoryForFile path
        use stream = File.Create(path)
        use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
        writer.WriteStartObject()
        writer.WriteString("schema", "percepta.application-verification/1")
        writer.WriteString("application", application)
        writer.WriteString("runId", runId)
        let folder = if address.IsFolder then Some address.Url else None
        writeAddress writer folder "baseUrl" address.Url
        // A served application is not a revision-bound input; this report is not a v1 evidence envelope.
        writer.WriteBoolean("revisionBoundEvidence", false)
        writer.WriteBoolean("allowNotApplicable", allowNotApplicable)
        writer.WriteBoolean("complete", complete)
        writer.WriteStartObject("counts")

        for name in [ "PASS"; "FAIL"; "NOT-BOUND"; "NOT-APPLICABLE" ] do
            writer.WriteNumber(name, runs |> List.filter (fun run -> Binding.verdictName run.Verdict = name) |> List.length)

        writer.WriteEndObject()
        writer.WriteStartArray("orphanBindings")
        orphans |> List.iter writer.WriteStringValue
        writer.WriteEndArray()
        writer.WriteStartArray("screens")

        for run in runs do
            writer.WriteStartObject()
            writer.WriteString("contract", run.ContractScreen)
            writer.WriteString("contractPath", run.ContractPath)
            writer.WriteString("verdict", Binding.verdictName run.Verdict)

            match run.Verdict with
            | Binding.Fail reason
            | Binding.NotApplicableVerdict reason -> writer.WriteString("reason", reason)
            | Binding.NotBoundVerdict -> writer.WriteString("reason", "The application's bindings do not mention this contract.")
            | Binding.Pass -> ()

            run.AppScreen |> Option.iter (fun value -> writer.WriteString("appScreen", value))
            run.Url |> Option.iter (writeAddress writer folder "url")
            writer.WriteStartArray("evidence")

            for record in run.Records do
                let status, reason = statusName record.Status
                writer.WriteStartObject()
                writer.WriteString("requirement", verificationId record.Requirement)
                writer.WriteString("kind", Compilation.evidenceKindName record.Kind)
                writer.WriteBoolean("required", record.Required)
                writer.WriteString("status", status)
                reason |> Option.iter (fun value -> writer.WriteString("reason", value))
                writer.WriteString("summary", record.Summary)
                writer.WriteStartArray("references")
                record.EvidenceReferences |> List.iter writer.WriteStringValue
                writer.WriteEndArray()
                writer.WriteEndObject()

            writer.WriteEndArray()
            writer.WriteEndObject()

        writer.WriteEndArray()
        writer.WriteEndObject()
        writer.Flush()

    /// Verifies every contract under the contracts directory against the application screens named in
    /// its bindings (docs/SCREEN-BINDING.md). Exit 0 only when the run is complete.
    let private runApplication root args runId writeResult =
        task {
            let resolvePath = resolveAbsolute root

            let bindingsPath =
                tryOption "--bindings" args |> Option.map resolvePath |> Option.defaultValue (Path.Combine(root, ".percepta", "bindings.json"))

            let contractsDirectory =
                tryOption "--contracts" args |> Option.map resolvePath |> Option.defaultValue (Path.Combine(root, ".percepta", "contracts"))

            let allowNotApplicable = hasFlag "--allow-not-applicable" args

            let readyTimeout =
                tryOption "--ready-timeout-ms" args
                |> Option.bind (fun value ->
                    match Double.TryParse(value, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
                    | true, parsed when parsed > 0.0 -> Some parsed
                    | _ -> None)
                |> Option.defaultValue 30000.0

            match tryOption "--base-url" args, File.Exists bindingsPath, Directory.Exists contractsDirectory with
            | None, _, _ ->
                return Error(2, [ "verify-app requires --base-url <url> (the served application, e.g. http://127.0.0.1:4321/)." ], ())
            | _, false, _ ->
                return Error(2, [ $"Screen bindings not found: {bindingsPath} (see docs/SCREEN-BINDING.md)." ], ())
            | _, _, false ->
                return Error(2, [ $"Contracts directory not found: {contractsDirectory}" ], ())
            | Some baseUrlText, true, true ->
                match applicationAddress baseUrlText, Binding.parse (File.ReadAllText bindingsPath) with
                | Error error, _ -> return Error(2, [ error ], ())
                | _, Error errors ->
                    return Error(2, $"Screen bindings are invalid ({bindingsPath})." :: errors, ())
                | Ok address, Ok bindings ->
                    let bindingsDirectory = Path.GetDirectoryName(bindingsPath)
                    let contractPaths = Directory.GetFiles(contractsDirectory, "*.json") |> Array.sort |> Array.toList
                    let loaded = contractPaths |> List.map (fun path -> path, loadContract path)

                    let runOne (path: string, result: Result<ScreenContract, string list>) =
                        task {
                            match result with
                            | Error errors ->
                                return
                                    {
                                        ContractScreen = Path.GetFileNameWithoutExtension path
                                        ContractPath = path
                                        Verdict = Binding.Fail("INVALID-CONTRACT: " + String.concat " | " errors)
                                        AppScreen = None
                                        Url = None
                                        Records = []
                                    }
                            | Ok contract ->
                                let screen = screenId contract.Id
                                let resolution = Binding.resolve bindings contract.Id

                                match resolution with
                                | Binding.ResolvedBound bound ->
                                    let url = Uri(Uri address.Url, bound.Path).AbsoluteUri
                                    // The query in the bindings is committed, so it is no secret.
                                    let urlWithoutQuery = url.Substring(0, url.IndexOfAny([| '?'; '#' |]) |> function -1 -> url.Length | index -> index)
                                    let evidenceRoot = Path.Combine(root, ".percepta", "evidence", "application", screen)

                                    let options: BrowserVerification.Options =
                                        {
                                            Url = url
                                            StateFixturePaths =
                                                bound.Fixtures
                                                |> List.map (fun fixture ->
                                                    if Path.IsPathRooted fixture then fixture else Path.GetFullPath(Path.Combine(bindingsDirectory, fixture)))
                                            ScreenshotDirectory = Path.Combine(evidenceRoot, "screenshots")
                                            BaselineDirectory = Path.Combine(root, ".percepta", "baselines", screen)
                                            UpdateBaselines = false
                                        }

                                    let missingFixtures = options.StateFixturePaths |> List.filter (File.Exists >> not)

                                    if not (List.isEmpty missingFixtures) then
                                        return
                                            {
                                                ContractScreen = screen
                                                ContractPath = path
                                                Verdict = Binding.Fail("Bound state fixtures are missing: " + String.concat ", " missingFixtures)
                                                AppScreen = Some bound.AppScreen
                                                Url = Some url
                                                Records = []
                                            }
                                    else
                                        let target: BrowserVerification.ScreenTarget =
                                            {
                                                AppScreen = bound.AppScreen
                                                StateInjection = bindings.StateInjection
                                                ReadyTimeoutMs = readyTimeout
                                            }

                                        let! adapterResults = BrowserVerification.verifyBoundWithout [ address.Url; urlWithoutQuery ] target options contract
                                        let records = recordsFor contract path adapterResults

                                        return
                                            {
                                                ContractScreen = screen
                                                ContractPath = path
                                                Verdict = Binding.verdict resolution records
                                                AppScreen = Some bound.AppScreen
                                                Url = Some url
                                                Records = records
                                            }
                                | _ ->
                                    return
                                        {
                                            ContractScreen = screen
                                            ContractPath = path
                                            Verdict = Binding.verdict resolution []
                                            AppScreen = None
                                            Url = None
                                            Records = []
                                        }
                        }

                    let runs = ResizeArray<ScreenRun>()

                    for item in loaded do
                        let! run = runOne item
                        runs.Add run

                    let runs = List.ofSeq runs

                    let orphans =
                        loaded
                        |> List.choose (fun (_, result) -> result |> Result.toOption |> Option.map _.Id)
                        |> Binding.orphans bindings
                        |> List.map screenId

                    let complete = Binding.complete allowNotApplicable orphans.Length (runs |> List.map _.Verdict)

                    let isWritten =
                        writeResult (fun output ->
                            writeApplicationReport output runId bindings.Application address allowNotApplicable orphans complete runs)

                    for run in runs do
                        let detail =
                            match run.Verdict with
                            | Binding.Fail reason
                            | Binding.NotApplicableVerdict reason -> reason
                            | Binding.NotBoundVerdict -> "not mentioned in the application's bindings"
                            | Binding.Pass -> defaultArg run.AppScreen ""

                        printfn "%-15s %-40s %s" (Binding.verdictName run.Verdict) run.ContractScreen detail

                    for orphan in orphans do
                        printfn "%-15s %-40s %s" "ORPHAN-BINDING" orphan "binding names a contract that does not exist"

                    printfn "Complete: %b" complete
                    return Ok(if isWritten && complete then 0 else 3)
        }

    let verifyAppCommand root args =
        let output =
            tryOption "--out" args
            |> Option.map (resolveAbsolute root)
            |> Option.defaultValue (Path.Combine(evidenceDirectory root, "application-verification.json"))

        let runId = Guid.NewGuid().ToString "D"

        let writeDidNotRun path superseded reason () =
            RunResult.writeDidNotRun path superseded reason (fun writer ->
                writer.WriteString("runId", runId)
                writer.WriteString("schema", "percepta.application-verification/1")
                writer.WriteBoolean("revisionBoundEvidence", false)
                writer.WriteStartArray "screens"
                writer.WriteEndArray())

        replacingResult (Some output) runId writeDidNotRun () (TypedAddress.hide root args) (fun writeResult ->
            task {
                let! result = runApplication root args runId writeResult

                if Result.isOk result then
                    printfn "Report: %s" output

                return result
            })


    let artifactMetadataCommand args =
        try
            match tryOption "--out" args, Percepta.Cli.EvidenceRuntime.artifactMetadata () with
            | _, Error error ->
                eprintfn "%s" error
                2
            | output, Ok metadata ->
                let json = EvidenceEnvelope.serializeArtifactMetadata metadata

                match output with
                | None -> printfn "%s" json
                | Some path ->
                    let full = Path.GetFullPath(path)
                    ensureDirectoryForFile full
                    File.WriteAllText(full, json)
                    printfn "Artifact metadata: %s" full

                0
        with ex ->
            eprintfn "Cannot emit Percepta artifact metadata: %s" ex.Message
            2

    let validateEvidenceCommand root args =
        let hide = TypedAddress.hide root args

        let evidencePath =
            tryOption "--evidence" args
            |> Option.map (fun path -> if Path.IsPathRooted path then path else Path.Combine(root, path))

        let outputPath =
            tryOption "--out" args
            |> Option.map (fun path -> if Path.IsPathRooted path then path else Path.Combine(root, path))

        let sourceRoot =
            tryOption "--source-root" args
            |> Option.map Path.GetFullPath
            |> Option.defaultValue root

        match evidencePath with
        | None ->
            eprintfn "validate-evidence requires --evidence <path>."
            2
        | Some missing when not (File.Exists missing) ->
            let path = hide missing

            let result =
                {
                    Status = Invalid
                    Findings =
                        [
                            {
                                Code = "PERCEPTA.EVIDENCE.PACKAGE_MISSING"
                                Message = $"Evidence package is unavailable: {path}"
                            }
                        ]
                }

            writeValidationResult outputPath path [] hide result
            3
        | Some path when (RunResult.didNotRunReason path).IsSome ->
            let reason = RunResult.didNotRunReason path |> Option.defaultValue ""

            let result =
                {
                    Status = Invalid
                    Findings =
                        [
                            {
                                Code = "PERCEPTA.EVIDENCE.DID_NOT_RUN"
                                Message = $"The verification did not run, so there is no evidence: {reason}"
                            }
                        ]
                }

            writeValidationResult outputPath path [] hide result
            3
        | Some path ->
            match EvidenceEnvelope.deserialize (File.ReadAllText(path)) with
            | Error errors ->
                let result =
                    {
                        Status = Invalid
                        Findings =
                            errors
                            |> List.map (fun message ->
                                {
                                    Code = "PERCEPTA.EVIDENCE.SCHEMA_INVALID"
                                    Message = message
                                })
                    }

                writeValidationResult outputPath path [] hide result
                3
            | Ok report ->
                match sourceIdentity sourceRoot with
                | Error error ->
                    let result =
                        {
                            Status = Unverifiable
                            Findings =
                                [
                                    {
                                        Code = "PERCEPTA.EVIDENCE.SOURCE_TRUST_UNAVAILABLE"
                                        Message = error
                                    }
                                ]
                        }

                    writeValidationResult outputPath path [] hide result
                    4
                | Ok(actualRoot, repository, revision) ->
                    let trustedArtifact =
                        tryOption "--trusted-artifact-metadata" args
                        |> Option.bind (fun metadataPath ->
                            let resolved =
                                if Path.IsPathRooted metadataPath then
                                    metadataPath
                                else
                                    Path.Combine(root, metadataPath)

                            if File.Exists resolved then
                                match EvidenceEnvelope.deserializeArtifactMetadata (File.ReadAllText(resolved)) with
                                | Ok metadata -> Some metadata
                                | Error _ -> None
                            else
                                None)

                    // An unrecognised remote is not even the same as another one, so no name may match.
                    let notThisRepository = if report.Repository = repository then "" else repository

                    let baseResult =
                        EvidenceEnvelope.validate
                            {
                                SourceRoot = actualRoot
                                Repository = if RemoteAddress.isSame report.Repository repository then report.Repository else notThisRepository
                                SourceRevision = revision
                                TrustedArtifact = trustedArtifact
                            }
                            report

                    let notes =
                        [
                            if report.LoadedFiles.IsNone then
                                $"Evidence contract {report.SchemaVersion} does not record the files the page loaded, so they were not checked."
                            if repository = RemoteAddress.Unrecognised then
                                $"The address of this Git remote is not recognised, so no evidence validates here. {RemoteAddress.Advice}"
                        ]

                    notes |> List.iter (eprintfn "Note: %s")

                    let findings code messages =
                        messages |> List.map (fun message -> { Code = code; Message = message })

                    let wrongInputs, wrongFiles = revisionMismatches actualRoot revision report

                    let revisionFindings =
                        findings
                            "PERCEPTA.EVIDENCE.INPUT_SOURCE_MISMATCH"
                            wrongInputs
                        @ findings
                            "PERCEPTA.EVIDENCE.LOADED_FILE_SOURCE_MISMATCH"
                            wrongFiles

                    let result =
                        if List.isEmpty revisionFindings then
                            baseResult
                        else
                            {
                                Status = Invalid
                                Findings = baseResult.Findings @ revisionFindings
                            }

                    writeValidationResult outputPath path notes hide result

                    match result.Status with
                    | Valid -> 0
                    | Invalid -> 3
                    | Unverifiable -> 4

    let doctorCommand root args =
        task {
            let contracts =
                match tryOption "--contract" args with
                | Some path -> [ if Path.IsPathRooted path then path else Path.Combine(root, path) ]
                | None -> discoverContracts root

            let mutable healthy = true

            if List.isEmpty contracts then
                healthy <- false
                eprintfn "No Percepta contracts found."

            for path in contracts do
                match loadContract path with
                | Ok contract -> printfn "Contract OK: %s (%s)" path (screenId contract.Id)
                | Error errors ->
                    healthy <- false
                    eprintfn "Contract FAILED: %s" path

                    for error in errors do
                        eprintfn "  %s" error

            let! browser = BrowserVerification.doctor ()

            match browser with
            | Ok message -> printfn "Browser OK: %s" message
            | Error error ->
                healthy <- false
                eprintfn "Browser FAILED: %s" error

            return if healthy then 0 else 4
        }

    let statusCommand root args =
        let explicitEvidence =
            tryOption "--evidence" args
            |> Option.map (fun path -> if Path.IsPathRooted path then path else Path.Combine(root, path))

        let files =
            match explicitEvidence with
            | Some path -> [ path ]
            | None ->
                let directory = Path.Combine(root, ".percepta", "evidence")

                if Directory.Exists directory then
                    Directory.GetFiles(directory, "*.evidence.json", SearchOption.AllDirectories)
                    |> Array.sort
                    |> Array.toList
                else
                    []

        if explicitEvidence.IsNone && File.Exists(lastAttemptPath root) then
            RunResult.didNotRunReason (lastAttemptPath root)
            |> Option.iter (fun reason ->
                printfn
                    "LAST ATTEMPT DID NOT RUN, and could not be tied to a contract. The results below are older. %s"
                    (Addresses.hideSecrets (reason.Split('\n')[0])))

        if List.isEmpty files then
            printfn "No Percepta evidence reports found."
            1
        else
            let head = sourceIdentity root |> Result.toOption |> Option.map (fun (_, _, revision) -> revision)

            for file in files do
                try
                    use document = JsonDocument.Parse(File.ReadAllText(file))
                    let rootElement = document.RootElement
                    let complete = rootElement.GetProperty("complete").GetBoolean()

                    match RunResult.didNotRunReason file with
                    | Some reason ->
                        let screen = jsonText file [ "screen" ] |> Option.defaultValue "(unknown screen)"
                        printfn "%s  DID NOT RUN  complete=false  %s  %s" screen file (Addresses.hideSecrets (reason.Split('\n')[0]))
                    | None ->
                        let screen = rootElement.GetProperty("screen").GetString()

                        let stale =
                            match jsonText file [ "sourceRevision" ], head with
                            | Some revision, Some current when revision <> current ->
                                $"  STALE: for commit {revision}, not the current {current}"
                            | _ -> ""

                        printfn "%s  complete=%b  %s%s" screen complete file stale
                with ex ->
                    eprintfn "%s" (TypedAddress.hide root args $"Could not read {file}: {ex.Message}")

            0

    /// `percepta spec-preflight` (PER-SPEC-PREFLIGHT): contradictions and interface gaps in a
    /// specification package before implementation. Exit 0 nothing blocking, 3 blocking findings,
    /// 2 unreadable input.
    let specPreflightCommand (root: string) args =
        let resolve (value: string) = if Path.IsPathRooted value then value else Path.Combine(root, value)
        let read name = tryOption name args |> Option.map (resolve >> File.ReadAllText)
        try
            let machines = read "--machines" |> Option.map Specification.readMachines |> Option.defaultValue []
            let invariants = read "--invariants" |> Option.map Specification.readInvariants |> Option.defaultValue []
            let types, operations = read "--interfaces" |> Option.map Specification.readInterfaces |> Option.defaultValue ([], [])
            let catalog = read "--catalog" |> Option.map Specification.readCatalog |> Option.defaultValue { Carrier = None; Commands = [] }
            let refusals = read "--refusals" |> Option.map Specification.readRefusals |> Option.defaultValue []
            let spec : Specification.Specification =
                { Machines = machines; Invariants = invariants; Types = types; Operations = operations
                  Catalog = catalog; UnsupportedObligations = refusals }
            let findings = Specification.analyze spec
            let json = Specification.toJson spec findings
            match tryOption "--out" args with
            | Some out ->
                let path = resolve out
                Directory.CreateDirectory(Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue ".") |> ignore
                File.WriteAllText(path, json + "\n")
            | None -> ()
            printfn "%s" json
            if findings |> List.exists _.Blocking then 3 else 0
        with
        | :? IOException as ex ->
            eprintfn "spec-preflight: %s" (TypedAddress.hide root args ex.Message)
            2
        | :? System.Text.Json.JsonException as ex ->
            eprintfn "spec-preflight: malformed JSON: %s" ex.Message
            2

    let usage () =
        printfn "Percepta CLI"
        printfn "  percepta compile [--contract path] [--out directory]"
        printfn "  percepta verify [--contract path] --url url-or-file [--fixture path ...] [--semantic-review path] [--update-baselines]"
        printfn "  percepta verify-app --base-url url [--bindings path] [--contracts directory] [--out path] [--allow-not-applicable] [--ready-timeout-ms n]"
        printfn "  percepta validate-evidence --evidence path --source-root path --trusted-artifact-metadata path [--out path]"
        printfn "  percepta artifact-metadata [--out path]"
        printfn "  percepta status [--evidence path]"
        printfn "  percepta doctor [--contract path]"
        printfn "  percepta install-browser"
        printfn "  percepta spec-preflight [--machines path] [--invariants path] [--interfaces path] [--catalog path] [--refusals path] [--out path]"
        printfn "  percepta version"

    /// The released version line (PERCEPTA-SEMCLI-001); a source build reports the project default.
    let versionCommand () =
        let assembly = System.Reflection.Assembly.GetExecutingAssembly()

        let version =
            System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
                assembly
            )
            |> Option.ofObj
            |> Option.map _.InformationalVersion
            |> Option.defaultValue "unknown"

        printfn "percepta %s" version
        0

let private runCommand root args =
    match args with
    | "compile" :: rest -> Cli.compileCommand root rest
    | "verify" :: rest -> Cli.verifyCommand root rest |> fun task -> task.GetAwaiter().GetResult()
    | "verify-app" :: rest -> Cli.verifyAppCommand root rest |> fun task -> task.GetAwaiter().GetResult()
    | "validate-evidence" :: rest -> Cli.validateEvidenceCommand root rest
    | "artifact-metadata" :: rest -> Cli.artifactMetadataCommand rest
    | "status" :: rest -> Cli.statusCommand root rest
    | "doctor" :: rest -> Cli.doctorCommand root rest |> fun task -> task.GetAwaiter().GetResult()
    | "spec-preflight" :: rest -> Cli.specPreflightCommand root rest
    | [ "install-browser" ] -> BrowserVerification.installChromium ()
    | [ "version" ]
    | [ "--version" ] -> Cli.versionCommand ()
    | _ ->
        Cli.usage ()
        1

/// Tells what went wrong without the secrets that an exception can quote.
let private explained root args command =
    try
        command ()
    with
    | ReportedFault _ -> reraise ()
    | ex -> raise (ReportedFault($"{ex.GetType().Name}: {TypedAddress.hide root args ex.Message}", None))

let private execute argv =
    let root = Cli.findRepositoryRoot (Directory.GetCurrentDirectory())
    let args = argv |> Array.toList

    match TypedAddress.unusableOutput args with
    | Some reason ->
        eprintfn "%s" (TypedAddress.hide root args reason)
        2
    | None -> explained root args (fun () -> runCommand root args)

[<EntryPoint>]
let main argv =
    let version =
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version
        |> Option.ofObj
        |> Option.map string

    let config = Aegis.configure "Percepta.Cli" version [ Sinks.console ]

    match Bootstrap.validate None config with
    | Result.Error problems ->
        for problem in problems do
            let _, message = Bootstrap.describe problem
            eprintfn "Aegis configuration error: %s" message

        10
    | Ok validated ->
        let scope = Aegis.scope validated "Percepta.Cli.Main" Map.empty

        let classify scope (ex: exn) =
            let explanation =
                match ex with
                | ReportedFault(_, Some result) -> $"The reason is in {result}."
                | ReportedFault(reason, None) -> reason
                | _ -> "No reason is known."

            Aegis.faultOf
                validated
                scope
                (FaultCode "PERCEPTA.CLI.UNHANDLED")
                UnknownFailure
                FaultSeverity.Error
                DegradedApplication
                RequiresIntervention
                ManualIntervention
                $"Percepta encountered an unexpected operational failure. {explanation}"
                ex

        match Aegis.capture validated scope classify (fun () -> execute argv) with
        | Ok exitCode -> exitCode
        | Result.Error fault ->
            eprintfn "%s Reference %s" fault.UserMessage fault.Id.Value
            10
