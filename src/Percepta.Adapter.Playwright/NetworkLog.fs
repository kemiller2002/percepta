namespace Percepta.Adapter.Playwright

open System
open System.IO
open System.Text.Json

/// Chromium's own log of its network use. It also shows what the browser context does not report,
/// such as speculative loading, and WebTransport in a worker.
module NetworkLog =

    type Contact = { Kind: string; Address: Uri }

    let launchArguments path = [ $"--log-net-log={path}"; "--net-log-capture-mode=Default" ]

    let private kinds = Map [ "URL_REQUEST", "network"; "WEB_TRANSPORT_CLIENT", "webtransport" ]

    let private property (name: string) (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Object then
            None
        else
            match element.TryGetProperty name with
            | true, value -> Some value
            | _ -> None

    let private remoteAddress (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String then
            None
        else
            match Uri.TryCreate(value.GetString(), UriKind.Absolute) with
            | true, address when List.contains address.Scheme [ "http"; "https"; "ws"; "wss" ] -> Some address
            | _ -> None

    /// Every address the browser contacted. Fails when the log is missing or cut off, because then
    /// nobody knows what the browser contacted. The browser must be closed.
    let contacts (path: string) =
        use document = JsonDocument.Parse(File.ReadAllBytes path)
        let root = document.RootElement

        let kindOfSource =
            root.GetProperty("constants").GetProperty("logSourceType").EnumerateObject()
            |> Seq.choose (fun source ->
                Map.tryFind source.Name kinds |> Option.map (fun kind -> source.Value.GetInt32(), kind))
            |> Map.ofSeq

        if kindOfSource.Count <> kinds.Count then
            raise (InvalidDataException "The browser's network log has an unknown format.")

        let events = root.GetProperty("events")

        // Starting a browser always leaves events, so an empty log means that nothing was recorded.
        if events.GetArrayLength() = 0 then
            raise (InvalidDataException "The browser's network log is empty.")

        events.EnumerateArray()
        |> Seq.choose (fun event ->
            let kind = Map.tryFind (event.GetProperty("source").GetProperty("type").GetInt32()) kindOfSource
            let address = property "params" event |> Option.bind (property "url") |> Option.bind remoteAddress
            Option.map2 (fun kind address -> { Kind = kind; Address = address }) kind address)
        |> Seq.distinct
        |> List.ofSeq
