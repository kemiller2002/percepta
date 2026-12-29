namespace Percepta.Cli

open System
open System.IO
open System.Reflection
open System.Text.Json
open Percepta.Core
open Percepta.Core.Evidence
open Percepta.Core.EvidenceEnvelope
open Percepta.Core.LoadedFiles
open Percepta.Adapter.Playwright

module EvidenceRuntime =

    let private normalizeSlashes (value: string) = value.Replace('\\', '/')

    let private normalizeRepository (value: string) =
        let trimmed = value.Trim().TrimEnd('/')
        let withoutGit =
            if trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase) then
                trimmed.Substring(0, trimmed.Length - 4)
            else
                trimmed

        if withoutGit.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase) then
            withoutGit.Substring("git@github.com:".Length)
        elif withoutGit.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) then
            withoutGit.Substring("https://github.com/".Length)
        elif withoutGit.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase) then
            withoutGit.Substring("http://github.com/".Length)
        else
            withoutGit

    let sourceIdentity root =
        match GitSource.topLevel root with
        | Error error -> Error($"Cannot establish the source repository: {error}")
        | Ok gitRoot ->
            match GitSource.run gitRoot [ "rev-parse"; "HEAD" ], GitSource.run gitRoot [ "config"; "--get"; "remote.origin.url" ] with
            | Ok revision, Ok repository when not (String.IsNullOrWhiteSpace repository) ->
                Ok(gitRoot, normalizeRepository repository, revision)
            | Error error, _ -> Error($"Cannot establish the source revision: {error}")
            | _, Error error -> Error($"Cannot establish the source repository identity: {error}")
            | _ -> Error "Cannot establish the source repository identity."

    let relativePath root path =
        let root = Path.GetFullPath(root)
        let full = Path.GetFullPath(path)
        let relative = Path.GetRelativePath(root, full) |> normalizeSlashes

        if relative = ".." || relative.StartsWith("../", StringComparison.Ordinal) then
            Error($"Path is outside the source repository: {path}")
        else
            Ok relative

    let private informationalVersion (assembly: Assembly) =
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        |> Option.ofObj
        |> Option.map _.InformationalVersion
        |> Option.defaultValue ""

    let private artifactVersionAndRevision () =
        let information = Assembly.GetExecutingAssembly() |> informationalVersion
        let separator = information.IndexOf('+')

        if separator <= 0 || separator = information.Length - 1 then
            Error(
                "The running Percepta artifact lacks source-revision build metadata; build or release it from a Git checkout."
            )
        else
            Ok(information.Substring(0, separator), information.Substring(separator + 1))

    let private dependencyFiles =
        [
            "FSharp.Core", "FSharp.Core.dll"
            "Microsoft.Playwright", "Microsoft.Playwright.dll"
            "EchelonFoundry.Aegis.Core", "Aegis.Core.dll"
        ]

    let private dependencies (assemblyPath: string) =
        try
            let baseDirectory = Path.GetDirectoryName(assemblyPath)
            let depsPath = Path.ChangeExtension(assemblyPath, ".deps.json")

            if not (File.Exists depsPath) then
                Error($"Resolved dependency manifest is unavailable: {depsPath}")
            else
                use document = JsonDocument.Parse(File.ReadAllText(depsPath))
                let libraries = document.RootElement.GetProperty("libraries")

                let resolveVersion name =
                    libraries.EnumerateObject()
                    |> Seq.tryPick (fun property ->
                        let separator = property.Name.LastIndexOf('/')

                        if separator > 0
                           && property.Name.Substring(0, separator).Equals(name, StringComparison.OrdinalIgnoreCase) then
                            Some(property.Name.Substring(separator + 1))
                        else
                            None)

                dependencyFiles
                |> List.map (fun (name, fileName) ->
                    let file = Path.Combine(baseDirectory, fileName)

                    match resolveVersion name with
                    | None -> Error($"Resolved dependency version is unavailable for {name}.")
                    | Some _ when not (File.Exists file) -> Error($"Resolved dependency artifact is unavailable: {file}")
                    | Some version ->
                        Ok
                            {
                                Name = name
                                Version = version
                                Digest = Some(sha256File file)
                                DigestAlgorithm = Some Sha256Algorithm
                            })
                |> List.fold (fun state item ->
                    match state, item with
                    | Error error, _ -> Error error
                    | _, Error error -> Error error
                    | Ok values, Ok value -> Ok(value :: values)) (Ok [])
                |> Result.map (List.sortBy _.Name)
        with ex ->
            Error($"Cannot resolve dependency identities: {ex.Message}")

    let artifactMetadata () =
        try
            let assembly = Assembly.GetExecutingAssembly()
            let assemblyPath = assembly.Location

            if String.IsNullOrWhiteSpace assemblyPath || not (File.Exists assemblyPath) then
                Error "The running Percepta assembly cannot be located for hashing."
            else
                match artifactVersionAndRevision (), dependencies assemblyPath with
                | Ok(version, revision), Ok resolved ->
                    Ok
                        {
                            SchemaVersion = MetadataSchemaVersion
                            Artifact =
                                {
                                    Name = "percepta-semantic"
                                    Version = version
                                    SourceRevision = revision
                                    Digest = sha256File assemblyPath
                                    DigestAlgorithm = Sha256Algorithm
                                }
                            Dependencies = resolved
                        }
                | Error error, _
                | _, Error error -> Error error
        with ex ->
            Error($"Cannot identify the running Percepta artifact: {ex.Message}")

    let private input role sourceRoot path =
        if not (File.Exists path) then
            let shown = if role = "target" then withoutSecrets path else path
            Error($"Required experiment input is unavailable: {shown}")
        else
            relativePath sourceRoot path
            |> Result.map (fun relative ->
                {
                    Role = role
                    Path = relative
                    Digest = sha256File path
                    DigestAlgorithm = Sha256Algorithm
                    GitConversion = None
                })

    let private at sourceRevision path reason =
        $"{path} {reason}. The source revision is {sourceRevision}."

    let private withRevision sourceRoot sourceRevision =
        GitSource.openRevision sourceRoot sourceRevision
        |> Result.mapError (fun error -> $"The commit {sourceRevision} cannot be read: {error}")

    // Visual baselines may be created by a prior run in the same controlled
    // workspace. They are still content-bound inputs, but are not source
    // files and therefore cannot be required to exist in the Git tree.
    let private isSource (input: InputIdentity) = input.Role <> "visual-baseline"

    /// The inputs, each with how it matched the commit, or why some do not.
    let private bindInputs sourceRoot sourceRevision (inputs: InputIdentity list) =
        withRevision sourceRoot sourceRevision
        |> Result.mapError List.singleton
        |> Result.bind (fun source ->
            let compared =
                inputs
                |> List.map (fun input ->
                    if not (isSource input) then
                        Ok input
                    else
                        match GitSource.compare source Loaded (Some input.Digest) input.Path with
                        | GitSource.Same -> Ok input
                        | GitSource.Converted how -> Ok { input with GitConversion = Some how }
                        | GitSource.Different reason -> Error(at sourceRevision input.Path reason))

            match compared |> List.choose (function Error reason -> Some reason | Ok _ -> None) with
            | [] -> compared |> List.choose Result.toOption |> Ok
            | reasons -> Error reasons)

    /// Why the evidence is wrong about one file, when it is. `stated` is the conversion it admits to.
    let private wrongAbout source sourceRevision outcome digest path stated =
        let matches how =
            if how = stated then
                None
            else
                Some(at sourceRevision path "matches the commit through another Git conversion than the evidence says")

        match GitSource.compare source outcome digest path with
        | GitSource.Same -> matches None
        | GitSource.Converted how -> matches (Some how)
        | GitSource.Different reason -> Some(at sourceRevision path reason)

    /// Inputs and loaded files that the evidence claims for the commit, but which it does not hold.
    let revisionMismatches sourceRoot sourceRevision (report: EvidenceReport) =
        match withRevision sourceRoot sourceRevision with
        | Error error -> [ error ], []
        | Ok source ->
            let inputs =
                report.Inputs
                |> List.filter isSource
                |> List.choose (fun input ->
                    wrongAbout source sourceRevision Loaded (Some input.Digest) input.Path input.GitConversion)

            let files =
                defaultArg report.LoadedFiles []
                |> List.filter _.BoundToSource
                |> List.choose (fun file ->
                    wrongAbout source sourceRevision file.Outcome file.Digest file.Location file.GitConversion)

            inputs, files

    /// Names each file the page loaded without its address, and compares it with the commit.
    let identifyLoadedFiles sourceRoot sourceRevision (loads: LoadRecorder.FileLoad list) =
        let source = withRevision sourceRoot sourceRevision

        let identify (load: LoadRecorder.FileLoad) digest =
            let file origin location =
                {
                    Origin = origin
                    Location = location
                    ResourceType = load.ResourceType
                    Outcome = load.Outcome
                    Digest = digest
                    BoundToSource = false
                    Reason = None
                    GitConversion = None
                }

            match load.Place with
            | LoadRecorder.Elsewhere origin -> file Remote origin
            | LoadRecorder.Hidden kind -> file Unobserved kind
            | LoadRecorder.OnDisk path ->
                match relativePath sourceRoot path with
                | Error _ -> file OutsideSource (Path.GetFileName(path.TrimEnd '/'))
                | Ok relative ->
                    let named = file SourceFile relative

                    let compared =
                        match load.Problem, source with
                        | Some problem, _ -> GitSource.Different problem
                        | None, Error error -> GitSource.Different error
                        | None, Ok source -> GitSource.compare source load.Outcome digest relative

                    match compared with
                    | GitSource.Same -> { named with BoundToSource = true }
                    | GitSource.Converted how -> { named with BoundToSource = true; GitConversion = Some how }
                    | GitSource.Different reason -> { named with Reason = Some reason }

        loads
        |> List.collect (fun load -> load.Digests |> List.map (identify load))
        |> List.distinct

    let collectInputs sourceRoot sourceRevision contractPath target fixturePaths semanticReview (baselineDirectory: string option) =
        let targetPath =
            match Uri.TryCreate(target, UriKind.Absolute) with
            | true, uri when uri.Scheme = Uri.UriSchemeFile -> Ok uri.LocalPath
            | true, uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps ->
                Error "The evidence contract requires a local target file whose actual content can be hashed."
            | _ -> Ok target

        let baselinePaths =
            baselineDirectory
            |> Option.filter Directory.Exists
            |> Option.map (fun directory ->
                Directory.GetFiles(directory, "*", SearchOption.AllDirectories) |> Array.sort |> Array.toList)
            |> Option.defaultValue []

        match targetPath with
        | Error error -> Error error
        | Ok targetFile ->
            let candidates =
                [ "contract", contractPath; "target", targetFile ]
                @ (fixturePaths |> List.map (fun path -> "fixture", path))
                @ (semanticReview |> Option.toList |> List.map (fun path -> "semantic-review", path))
                @ (baselinePaths |> List.map (fun path -> "visual-baseline", path))

            candidates
            |> List.map (fun (role, path) -> input role sourceRoot path)
            |> List.fold (fun state item ->
                match state, item with
                | Error error, _ -> Error error
                | _, Error error -> Error error
                | Ok values, Ok value -> Ok(value :: values)) (Ok [])
            |> Result.map (List.sortBy (fun value -> value.Role, value.Path))
            |> Result.bind (fun inputs ->
                bindInputs sourceRoot sourceRevision inputs
                |> Result.mapError (fun reasons ->
                    "Experiment inputs are not bound to the reported source revision: " + String.concat " | " reasons))

    let evidenceReferences
        (sourceRoot: string)
        (sourceRevision: string)
        (inputs: InputIdentity list)
        (records: EvidenceRecord list)
        =
        let inputPaths = inputs |> List.map _.Path |> Set.ofList

        records
        |> List.collect _.EvidenceReferences
        |> List.choose (fun path ->
            let resolved =
                if Path.IsPathRooted path then path else Path.Combine(sourceRoot, path)

            if File.Exists resolved then
                match relativePath sourceRoot resolved with
                | Ok relative when not (Set.contains relative inputPaths) ->
                    Some
                        {
                            Kind = "verification-artifact"
                            Path = relative
                            SourceRevision = sourceRevision
                            Digest = sha256File resolved
                            DigestAlgorithm = Sha256Algorithm
                        }
                | _ -> None
            else
                None)
        |> List.distinctBy (fun value -> value.Path)
        |> List.sortBy _.Path

    let private normalizeEvaluationReferences (sourceRoot: string) (records: EvidenceRecord list) =
        let rec normalizeReferences (normalized: string list) (remaining: string list) =
            match remaining with
            | [] -> Ok(List.rev normalized)
            | reference :: remaining ->
                let normalizedReference =
                    if Path.IsPathRooted reference then
                        relativePath sourceRoot reference
                    else
                        Ok(normalizeSlashes reference)

                match normalizedReference with
                | Error error -> Error error
                | Ok value -> normalizeReferences (value :: normalized) remaining

        let rec normalizeRecords (normalized: EvidenceRecord list) (remaining: EvidenceRecord list) =
            match remaining with
            | [] -> Ok(List.rev normalized)
            | record :: remaining ->
                match normalizeReferences [] record.EvidenceReferences with
                | Error error -> Error error
                | Ok references ->
                    normalizeRecords
                        ({ record with EvidenceReferences = references } :: normalized)
                        remaining

        normalizeRecords [] records

    let createReport
        sourceRoot
        repository
        sourceRevision
        experimentId
        runId
        createdAt
        screen
        (inputs: InputIdentity list)
        (loadedFiles: LoadedFile list)
        configuration
        artifact
        dependencies
        (results: EvidenceRecord list)
        (references: EvidenceReference list)
        =
        match normalizeEvaluationReferences sourceRoot results with
        | Error error ->
            Error($"Evaluation evidence references must resolve within the source repository: {error}")
        | Ok normalizedResults when List.isEmpty references ->
            Error "No durable evidence artifacts were produced; evidence cannot be written."
        | Ok _ when
            inputs
            |> List.exists (fun input ->
                input.Role = "target"
                && not (loadedFiles |> List.exists (fun file -> file.Origin = SourceFile && file.Location = input.Path)))
            ->
            Error "The browser did not report loading the target, so the loaded files are not known."
        | Ok normalizedResults ->
            let resultsAcceptable =
                normalizedResults
                |> List.filter _.Required
                |> List.forall (fun record -> Evidence.isAcceptable record.Status)

            let outcome =
                if resultsAcceptable && loadedFiles |> List.forall _.BoundToSource then
                    Satisfied
                else
                    NotSatisfied

            let report =
                {
                    SchemaVersion = SchemaVersion
                    ExperimentId = experimentId
                    RunId = runId
                    CreatedAt = createdAt
                    Repository = repository
                    SourceRevision = sourceRevision
                    Inputs = inputs
                    InputDigest = computeInputDigest inputs
                    InputDigestAlgorithm = Sha256Algorithm
                    LoadedFiles = Some loadedFiles
                    Configuration = configuration
                    ConfigurationDigest = computeConfigurationDigest configuration
                    ConfigurationDigestAlgorithm = Sha256Algorithm
                    Artifact = artifact
                    Dependencies = dependencies
                    Outcome = outcome
                    EvaluationResults = normalizedResults
                    EvidenceReferences = references
                    EvidenceDigest = String.replicate 64 "0"
                    EvidenceDigestAlgorithm = Sha256Algorithm
                    Screen = screen
                }

            Ok(withEvidenceDigest report)

    let validationStatusName =
        function
        | Valid -> "VALID"
        | Invalid -> "INVALID"
        | Unverifiable -> "UNVERIFIABLE"

    let writeValidationResult (path: string option) (evidencePath: string) (notes: string list) (result: ValidationResult) =
        let write (stream: Stream) =
            use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
            writer.WriteStartObject()
            writer.WriteString("schemaVersion", MetadataSchemaVersion)
            writer.WriteString("status", validationStatusName result.Status)
            writer.WriteString("evidence", evidencePath)
            writer.WritePropertyName("findings")
            writer.WriteStartArray()

            for finding in result.Findings do
                writer.WriteStartObject()
                writer.WriteString("code", finding.Code)
                writer.WriteString("message", finding.Message)
                writer.WriteEndObject()

            writer.WriteEndArray()

            if not notes.IsEmpty then
                writer.WriteStartArray "notes"
                notes |> List.iter writer.WriteStringValue
                writer.WriteEndArray()

            writer.WriteEndObject()
            writer.Flush()

        match path with
        | Some output ->
            let directory = Path.GetDirectoryName(output)

            if not (String.IsNullOrWhiteSpace directory) then
                Directory.CreateDirectory(directory) |> ignore

            use stream = File.Create(output)
            write stream
        | None -> write (Console.OpenStandardOutput())
