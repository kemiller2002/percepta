namespace Percepta.Core

open System
open System.Text
open System.Text.RegularExpressions

/// The files a page loaded during a run, and whether each one is the file held by the commit.
module LoadedFiles =

    type Origin =
        | SourceFile
        | OutsideSource
        | Remote
        /// A worker or connection that can load code without the files being seen.
        | Unobserved

    type LoadOutcome =
        | Loaded
        | LoadFailed
        | Redirected
        | Unfinished

    type LoadedFile =
        {
            Origin: Origin
            /// A path in the source repository, a bare file name outside it, or the origin of a remote address.
            Location: string
            ResourceType: string
            Outcome: LoadOutcome
            Digest: string option
            BoundToSource: bool
            /// Why the file is not bound to the source revision.
            Reason: string option
            /// How Git changed the committed content into this one. None when both are the same bytes.
            GitConversion: string option
        }

    let origins =
        [ SourceFile, "source"; OutsideSource, "outside-source"; Remote, "remote"; Unobserved, "unobserved" ]

    let outcomes =
        [ Loaded, "loaded"; LoadFailed, "failed"; Redirected, "redirected"; Unfinished, "unfinished" ]

    let nameIn names value =
        names |> List.find (fst >> (=) value) |> snd

    let tryNamed names name =
        names |> List.tryFind (snd >> (=) name) |> Option.map fst

    /// Scheme, host and port only. Paths, queries, fragments and user names can hold secrets.
    let originOf (address: Uri) =
        if String.IsNullOrEmpty address.Authority then
            $"{address.Scheme}:"
        else
            $"{address.Scheme}://{address.Authority}"

    /// Text only when the bytes are valid UTF-8.
    let strictText (bytes: byte array) =
        try
            Some(UTF8Encoding(false, true).GetString bytes)
        with :? DecoderFallbackException ->
            None

    /// The bytes that a percent-encoded address stands for.
    let percentDecoded (value: string) =
        let rec decode index bytes =
            if index >= value.Length then
                List.rev bytes |> Array.concat
            elif value[index] = '%' && index + 2 < value.Length && Uri.IsHexDigit value[index + 1] && Uri.IsHexDigit value[index + 2] then
                decode (index + 3) ([| Convert.ToByte(value.Substring(index + 1, 2), 16) |] :: bytes)
            else
                decode (index + 1) (Encoding.UTF8.GetBytes(value.Substring(index, 1)) :: bytes)

        decode 0 []

    let private querySeparator = Regex(@"[?#]|%3f|%23", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)
    let private credentials = Regex(@"([A-Za-z][A-Za-z0-9+.\-]*:/*|//).*@", RegexOptions.Compiled)
    let private queryInText = Regex(@"([?#]|%3f|%23)[^\s""'<>|]+", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)

    /// An address or path as typed, without credentials and without anything after `?` or `#`.
    let withoutSecrets (address: string) =
        let found = querySeparator.Match address
        let shortened = if found.Success then address.Substring(0, found.Index) else address
        credentials.Replace(shortened, "$1")

    let private addressPattern = Regex(@"[A-Za-z][A-Za-z0-9+.\-]*://[^\s""'<>]+", RegexOptions.Compiled)

    /// Reduces every address in a message to its origin. A file address keeps its path.
    let redactAddresses (message: string) =
        let shorten (found: Match) =
            match Uri.TryCreate(found.Value, UriKind.Absolute) with
            | true, address when address.IsFile -> "file://" + withoutSecrets address.AbsolutePath
            | true, address -> originOf address
            | _ -> "[address removed]"

        let shortened = addressPattern.Replace(message, shorten)
        queryInText.Replace(shortened, "")

    let describeUnbound file =
        let reason =
            match file.Origin, file.Reason with
            | Remote, _ ->
                "comes from another origin, so no commit can vouch for it. Copy the file into the repository and load it from there"
            | Unobserved, _ -> "can load code that Percepta cannot see, so no commit can vouch for it. Remove it from the page under test"
            | OutsideSource, _ -> "is outside the source repository. Copy the file into the repository"
            | SourceFile, Some reason -> reason
            | SourceFile, None -> "is not the file held by the commit"

        $"{file.Location} ({file.ResourceType}, {nameIn outcomes file.Outcome}) {reason}."
