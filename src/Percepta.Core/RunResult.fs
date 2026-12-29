namespace Percepta.Core

open System
open System.IO
open System.Text.Json
open Percepta.Core.EvidenceEnvelope

/// Result files of runs that did not happen, and the earlier results they replace.
module RunResult =

    [<Literal>]
    let DidNotRunOutcome = "did-not-run"

    /// An earlier result, kept unchanged beside the new one under another name.
    type Superseded = { File: string; Digest: string }

    let private readRoot path =
        try
            use document = JsonDocument.Parse(File.ReadAllText path)
            let root = document.RootElement
            if root.ValueKind = JsonValueKind.Object then Some(root.Clone()) else None
        with :? JsonException ->
            None

    let private property (name: string) (element: JsonElement) =
        match element.TryGetProperty name with
        | true, value -> Some value
        | _ -> None

    let private text name element =
        property name element
        |> Option.filter (fun value -> value.ValueKind = JsonValueKind.String)
        |> Option.map _.GetString()

    let private didNotRun root = text "outcome" root = Some DidNotRunOutcome

    /// Why the run behind this result did not happen, or None for any other file.
    let didNotRunReason path =
        readRoot path
        |> Option.filter didNotRun
        |> Option.map (text "reason" >> Option.defaultValue "No reason was recorded.")

    /// The run that wrote this result, when the file names one.
    let runIdOf path =
        if File.Exists path then readRoot path |> Option.bind (text "runId") else None

    let private keptBy path root =
        property "supersededEvidence" root
        |> Option.bind (fun kept ->
            match text "file" kept, text "digest" kept with
            | Some file, Some digest -> Some { File = file; Digest = digest }
            | _ -> None)
        |> Option.filter (fun kept -> File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath path), kept.File)))

    /// Moves an earlier result aside, so it can no longer be read as the result of the new run.
    let supersede (path: string) =
        if not (File.Exists path) then
            None
        else
            match readRoot path |> Option.filter didNotRun with
            | Some root -> keptBy path root
            | None ->
                let digest = sha256File path

                let name =
                    $"{Path.GetFileNameWithoutExtension path}.superseded-{digest.Substring(0, 12)}{Path.GetExtension path}"

                File.Move(path, Path.Combine(Path.GetDirectoryName(Path.GetFullPath path), name), true)
                Some { File = name; Digest = digest }

    /// Writes a result that says plainly that the run did not happen.
    let writeDidNotRun (path: string) (superseded: Superseded option) (reason: string) (writeFields: Utf8JsonWriter -> unit) =
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath path)) |> ignore
        use stream = File.Create path
        use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
        writer.WriteStartObject()
        writer.WriteString("outcome", DidNotRunOutcome)
        writer.WriteBoolean("complete", false)
        writer.WriteString("reason", LoadedFiles.redactAddresses reason)

        match superseded with
        | Some kept ->
            writer.WriteStartObject "supersededEvidence"
            writer.WriteString("file", kept.File)
            writer.WriteString("digest", kept.Digest)
            writer.WriteString("digestAlgorithm", Sha256Algorithm)
            writer.WriteEndObject()
        | None -> ()

        writeFields writer
        writer.WriteEndObject()

    /// The evidence contract's fields for a run that did not happen.
    let evidenceFields (runId: string) (screen: string option) (createdAt: DateTimeOffset) records (writer: Utf8JsonWriter) =
        writer.WriteString("schemaVersion", SchemaVersion)
        writer.WriteString("runId", runId)
        writer.WriteString("createdAt", createdAt.ToString "O")
        writer.WriteString("generatedAtUtc", createdAt.ToString "O")

        screen
        |> Option.iter (fun value ->
            writer.WriteString("experimentId", value)
            writer.WriteString("screen", value))

        writer.WriteStartArray "results"
        records |> List.iter (writeEvidenceRecord writer)
        writer.WriteEndArray()
