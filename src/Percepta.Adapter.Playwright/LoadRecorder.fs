namespace Percepta.Adapter.Playwright

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Threading.Tasks
open Microsoft.Playwright
open Percepta.Core
open Percepta.Core.LoadedFiles

/// Gives a browser context its local files, and reports every file its pages, frames and workers asked for.
module LoadRecorder =

    type Place =
        | OnDisk of path: string
        | Elsewhere of origin: string
        /// Something that can load code without Percepta seeing the files.
        | Hidden of kind: string

    type FileLoad =
        {
            Place: Place
            ResourceType: string
            Outcome: LoadOutcome
            /// The distinct contents seen: two when a local file changed during the run.
            Digests: string option list
            /// Why this load can never count as the commit's.
            Problem: string option
        }

    /// How a request for a local file was answered.
    type private Answer =
        /// The browser got a private copy of exactly these bytes.
        | Served of copy: string * digest: string
        | Refused of problem: string option

    let private settleTime = TimeSpan.FromSeconds 5.0
    let private bodyTime = TimeSpan.FromSeconds 10.0

    /// Content the page made itself, from files that are recorded, is not a file.
    let private placeOf (address: string) =
        match Uri.TryCreate(address, UriKind.Absolute) with
        | true, uri when List.contains uri.Scheme [ "data"; "blob"; "about" ] -> None
        | true, uri when uri.IsFile && String.IsNullOrEmpty uri.Host -> Some(OnDisk uri.LocalPath)
        | true, uri -> Some(Elsewhere(Addresses.originOf uri))
        | _ -> Some(Elsewhere "unknown")

    // The browser reports decoded text, which loses a byte-order mark, so the disk is read instead.
    let private contentOf path =
        try
            if File.Exists path then Some(File.ReadAllBytes path) else None
        with
        | :? IOException
        | :? UnauthorizedAccessException -> None

    let private digestOf path =
        try
            if File.Exists path then Some(EvidenceEnvelope.sha256File path) else None
        with
        | :? IOException
        | :? UnauthorizedAccessException -> None

    /// Each file is read once at the end, however often it was loaded.
    let private digestsAtEnd () =
        let known = ConcurrentDictionary<string, Lazy<string option>>()
        fun path -> known.GetOrAdd(path, (fun path -> lazy (digestOf path))).Value

    let private hasReadableName (address: string) =
        Uri(address).AbsolutePath |> percentDecoded |> strictText |> Option.isSome

    /// Answers a local request with a private copy of bytes that are hashed first, so the file on the
    /// disk cannot change between the hash and the use. Chromium opens the copy as it would open the
    /// file, with the same rules, and the page sees the address it asked for.
    let private answer folder (faults: ConcurrentQueue<exn>) (answers: ConcurrentDictionary<IRequest, Answer>) (route: IRoute) : Task =
        let request = route.Request
        let path = Uri(request.Url).LocalPath

        let refuse problem =
            answers[request] <- Refused problem
            route.AbortAsync "failed"

        if not (hasReadableName request.Url) then
            refuse (Some "has a name that is not UTF-8 text. Rename the file")
        elif Directory.Exists path then
            refuse (Some "is a folder, and its listing is not in the commit")
        else
            match contentOf path with
            | None -> refuse None
            | Some content ->
                try
                    let copy, digest = PrivateFolder.copyOf folder path content
                    answers[request] <- Served(copy, digest)
                    route.ContinueAsync(RouteContinueOptions(Url = Uri(copy).AbsoluteUri))
                with fault ->
                    // Without an answer the browser would wait until its time is up.
                    faults.Enqueue fault
                    refuse (Some "could not be copied for the browser")

    let private bodyDigest (request: IRequest) =
        task {
            try
                let! response = request.ResponseAsync().WaitAsync bodyTime
                let! body = response.BodyAsync().WaitAsync bodyTime
                return Some(EvidenceEnvelope.sha256Bytes body)
            with _ ->
                // The browser no longer holds the content. The file is still recorded, without a digest.
                return None
        }

    /// Whether a failed request ended without any answer. Chromium gives some requests up before it
    /// sends them on: its own rules refuse them, or the page no longer wants them. Nothing was read then.
    let private gotNothing (request: IRequest) =
        task {
            try
                let! response = request.ResponseAsync().WaitAsync bodyTime
                return isNull response
            with _ ->
                return false
        }

    /// Kinds of page and worker whose requests the browser context reports.
    let private observedTargets = [ "browser"; "tab"; "page"; "iframe"; "worker" ]

    /// Reports every other kind, such as a shared worker, whose requests nobody sees.
    let private watchTargets (browser: IBrowser) (hidden: ConcurrentQueue<string>) =
        task {
            let! session = browser.NewBrowserCDPSessionAsync()

            session
                .Event("Target.targetCreated")
                .add_OnEvent (
                    EventHandler<_>(fun _ message ->
                        let kind = message.Value.GetProperty("targetInfo").GetProperty("type").GetString()

                        if not (List.contains kind observedTargets) then
                            hidden.Enqueue kind)
                )

            let everyKind = Dictionary<string, obj>()
            everyKind["discover"] <- true
            everyKind["filter"] <- [| dict [ "exclude", box false ] |]
            let! _ = session.SendAsync("Target.setDiscoverTargets", everyKind)

            // An answer from the browser arrives after every event that came before it.
            return fun () -> task { return! session.SendAsync "Target.getTargets" }
        }

    /// WebRTC connections, which no request and no network log shows. The page still gets them, and the run is not complete.
    let private connectionScript =
        """(() => {
  const report = globalThis.__perceptaConnection;
  delete globalThis.__perceptaConnection;
  for (const name of ['RTCPeerConnection', 'webkitRTCPeerConnection']) {
    const original = globalThis[name];
    if (!original) continue;
    const wrapper = new Proxy(original, {
      construct(target, values, made) { report(name); return Reflect.construct(target, values, made); }
    });
    original.prototype.constructor = wrapper;
    globalThis[name] = wrapper;
  }
})()"""

    let rec private settle isOpen (deadline: DateTime) : Task =
        task {
            if isOpen () && DateTime.UtcNow < deadline then
                do! Task.Delay 50
                return! settle isOpen deadline
        }

    let private unseen place kind =
        {
            Place = place
            ResourceType = kind
            Outcome = Unfinished
            Digests = [ None ]
            Problem = None
        }

    /// Starts watching. The returned function waits briefly for open requests, then reports.
    let private watch folder faults (browser: IBrowser) (context: IBrowserContext) =
        task {
            let requests = ConcurrentQueue<IRequest * Place>()
            let answers = ConcurrentDictionary<IRequest, Answer>(HashIdentity.Reference)
            let finished = ConcurrentDictionary<IRequest, unit>(HashIdentity.Reference)
            let sockets = ConcurrentQueue<Place>()
            let hidden = ConcurrentQueue<string>()

            let! allTargetsSeen = watchTargets browser hidden

            context.Request.Add(fun request ->
                placeOf request.Url |> Option.iter (fun place -> requests.Enqueue(request, place)))

            context.RequestFinished.Add(fun request -> finished[request] <- ())
            context.Page.Add(fun page -> page.WebSocket.Add(fun socket -> placeOf socket.Url |> Option.iter sockets.Enqueue))

            let isLocal (address: string) =
                match placeOf address with
                | Some(OnDisk _) -> true
                | _ -> false

            let! _ = context.RouteAsync(Func<string, bool> isLocal, Func<IRoute, Task>(answer folder faults answers))

            let! _ =
                context.ExposeBindingAsync(
                    "__perceptaConnection",
                    Action<BindingSource, string>(fun _ name -> hidden.Enqueue(name.Replace("webkit", "").ToLowerInvariant()))
                )

            let! _ = context.AddInitScriptAsync connectionScript

            let outcomeOf (request: IRequest) =
                if not (isNull request.RedirectedTo) then Redirected
                elif not (isNull request.Failure) then LoadFailed
                elif finished.ContainsKey request then Loaded
                else Unfinished

            let isOpen () =
                requests |> Seq.exists (fun (request, _) -> outcomeOf request = Unfinished)

            /// The contents of a local file that Percepta answered for, or that the browser gave up unread.
            let localContents digestOf (request: IRequest) outcome path wasUnread =
                match answers.TryGetValue request with
                | true, Served(copy, digest) when digestOf copy <> Some digest ->
                    [ Some digest ], Some "was changed on its way to the browser"
                | true, Served(_, digest) -> [ Some digest; digestOf path ], None
                | true, Refused(Some problem) -> [ digestOf path ], Some problem
                | true, Refused None -> [ None; digestOf path ], None
                | false, _ when wasUnread -> [ digestOf path ], None
                | false, _ when outcome = Unfinished ->
                    [ None ], Some "was asked for, but Percepta never got to answer the request, so what the browser read is not known"
                | _ -> [ None ], Some "was read by the browser itself, so its content is not known"

            let report digestOf (request: IRequest, place) =
                task {
                    let outcome = outcomeOf request

                    let! digests, problem =
                        match place, outcome with
                        | OnDisk path, _ ->
                            task {
                                let! wasUnread =
                                    if outcome = LoadFailed && not (answers.ContainsKey request) then
                                        gotNothing request
                                    else
                                        Task.FromResult false

                                return localContents digestOf request outcome path wasUnread
                            }
                        | _, Loaded ->
                            task {
                                let! digest = bodyDigest request
                                return [ digest ], None
                            }
                        | _ -> Task.FromResult([ None ], None)

                    return
                        {
                            Place = place
                            ResourceType = request.ResourceType
                            Outcome = outcome
                            Digests = List.distinct digests
                            Problem = problem
                        }
                }

            return
                fun () ->
                    task {
                        do! settle isOpen (DateTime.UtcNow + settleTime)
                        let! _ = allTargetsSeen ()
                        let! files = requests.ToArray() |> Array.map (report (digestsAtEnd ())) |> Task.WhenAll

                        return
                            [
                                yield! files
                                yield! sockets.ToArray() |> Array.map (fun place -> unseen place "websocket")
                                yield! hidden.ToArray() |> Array.map (fun kind -> unseen (Hidden kind) kind)
                            ]
                    }
        }

    /// Adds what the network log shows and the context did not report. The browser must be closed.
    let private withContacts networkLog loads =
        let addressOf (address: Uri) = $"{address.Host}:{address.Port}"

        let reported =
            loads
            |> List.choose (fun load ->
                match load.Place with
                | Elsewhere origin ->
                    match Uri.TryCreate(origin, UriKind.Absolute) with
                    | true, address -> Some(addressOf address)
                    | _ -> None
                | _ -> None)
            |> Set.ofList

        let missed =
            NetworkLog.contacts networkLog
            |> List.filter (fun contact -> contact.Kind <> "network" || not (reported.Contains(addressOf contact.Address)))
            |> List.map (fun contact -> unseen (Elsewhere(Addresses.originOf contact.Address)) contact.Kind)

        loads @ List.distinct missed

    /// What a browser run does about files.
    type Recorder =
        {
            LaunchArguments: string list
            Watch: IBrowser -> IBrowserContext -> Task<unit -> Task<FileLoad list>>
            AfterClose: FileLoad list -> FileLoad list
            /// Raises when the run went wrong because Percepta could not keep its own files.
            CheckOwnFiles: unit -> unit
        }

    let recorder folder =
        let networkLog = PrivateFolder.networkLog folder
        let faults = ConcurrentQueue<exn>()

        {
            LaunchArguments = NetworkLog.launchArguments networkLog
            Watch = watch folder faults
            AfterClose = withContacts networkLog
            CheckOwnFiles =
                fun () ->
                    match faults.TryPeek() with
                    | true, fault -> raise fault
                    | _ -> PrivateFolder.check folder
        }

    let ignoreFiles =
        {
            LaunchArguments = []
            Watch = fun _ _ -> Task.FromResult(fun () -> Task.FromResult<FileLoad list> [])
            AfterClose = id
            CheckOwnFiles = ignore
        }
