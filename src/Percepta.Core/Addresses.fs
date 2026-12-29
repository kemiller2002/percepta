namespace Percepta.Core

open System
open System.Text
open System.Text.RegularExpressions

/// Addresses can hold secrets: a user name, a password, a query and a fragment. These functions take them out
/// of addresses and of texts that quote addresses. A secret inside a path is not recognised.
module Addresses =

    let private options = RegexOptions.Compiled ||| RegexOptions.IgnoreCase ||| RegexOptions.Singleline

    /// Scheme, host and port only.
    let originOf (address: Uri) =
        if String.IsNullOrEmpty address.Authority then
            $"{address.Scheme}:"
        else
            $"{address.Scheme}://{address.Authority}"

    type private Parts =
        {
            Shown: string
            /// Everything before the `@`.
            Credentials: string option
            /// From the first `?` or `#` on.
            Rest: string
        }

    let private querySeparator = Regex(@"[?#]|%3f|%23", options)
    let private validAddress = Regex(@"^([a-z][a-z0-9+.\-]*://)(?:([^/\\?#]*)@)?([^?#]*)(.*)\z", options)

    // Text that is no valid address can still be a mistyped one, so everything up to the last `@` goes.
    let private mistyped =
        [
            Regex(@"^([a-z][a-z0-9+.\-]+:[/\\]+|(?:https?|wss?|ftp|file):|(?:https?|wss?|ftp)?//)(.*)(?:@|%40)", options)
            Regex(@"^()([^/\\]*(?::|%3a)[^/\\]*)(?:@|%40)", options)
            Regex(@"^([a-z][a-z0-9+.\-]+:)(.*)@", options)
            Regex(@"^()([^/\\?#]+)@", options)
        ]

    let private cut (text: string) =
        let found = querySeparator.Match text
        if found.Success then text.Substring(0, found.Index), text.Substring found.Index else text, ""

    let private split (address: string) =
        let withoutCredentials (text: string) =
            let shown, rest = cut text
            { Shown = shown; Credentials = None; Rest = rest }

        match Uri.TryCreate(address, UriKind.Absolute) with
        | true, uri when uri.IsFile && not (address.StartsWith "//") -> withoutCredentials address
        | true, uri when uri.Host <> "" && (validAddress.Match address).Success ->
            let groups = (validAddress.Match address).Groups

            {
                Shown = groups[1].Value + groups[3].Value
                Credentials = if groups[2].Success then Some groups[2].Value else None
                Rest = groups[4].Value
            }
        | _ ->
            match mistyped |> List.map (fun shape -> shape.Match address) |> List.tryFind _.Success with
            | Some found ->
                { withoutCredentials (found.Groups[1].Value + address.Substring found.Length) with Credentials = Some found.Groups[2].Value }
            | None -> withoutCredentials address

    /// An address or path as typed, without credentials and without anything after `?` or `#`.
    let withoutSecrets address = (split address).Shown

    /// The parts that `withoutSecrets` takes out of an address.
    let leftOutOf address =
        let parts = split address
        let startsWith (mark: string) = parts.Rest.StartsWith(mark, StringComparison.OrdinalIgnoreCase)

        [
            if parts.Credentials |> Option.exists (fun text -> text.Trim ':' <> "") then "user name and password"
            if startsWith "?" || startsWith "%3f" then "query"
            if parts.Rest.Contains '#' || parts.Rest.Contains "%23" then "fragment"
        ]

    /// Matches a secret as typed, decoded, or with any of its characters percent-encoded.
    let private anyFormOf (secret: string) =
        let encoded (character: string) =
            Encoding.UTF8.GetBytes character |> Array.map (fun value -> $"%%{value:X2}") |> String.concat ""

        let matching (text: string) =
            Regex.Replace(text, "/{2,}", "/").EnumerateRunes()
            |> Seq.map (fun rune ->
                let character = rune.ToString()
                let either = $"(?:{Regex.Escape character}|{encoded character})"
                // Browsers drop line breaks, and paths lose repeated slashes.
                if Rune.IsControl rune then either + "?" elif character = "/" then either + "+" else either)
            |> String.concat ""

        [ secret; Uri.UnescapeDataString secret ] |> List.distinct |> List.map matching |> String.concat "|" |> sprintf "(?:%s)"

    // Placeholders stand where a secret was while a text is shortened. They read as a word, a user name and a
    // query, so that an address around one stays whole and its other secrets are still found.
    let private secretMark = "qzxsecretxzq"
    let private credentialsMark = "qzxcredentialsxzq@"
    let private queryMark = "?qzxquery=xzq"

    let private withoutMarks (text: string) =
        text.Replace(credentialsMark, "").Replace(queryMark, "").Replace(secretMark, "[left out]")

    /// The patterns that find an address's secrets in a text, each with the placeholder that takes their place.
    let private knownSecrets address =
        let parts = split address
        let apart = "(?:(?<![a-z0-9])|(?<=xzq))", "(?:(?![a-z0-9])|(?=qzx))"

        let alone shortest (secret: string) =
            [
                if secret.Length >= 8 then
                    anyFormOf secret, secretMark
                elif secret.Length >= shortest then
                    fst apart + anyFormOf secret + snd apart, secretMark
            ]

        let credentials =
            match parts.Credentials with
            | None
            | Some "" -> []
            | Some text ->
                let separator = Regex.Match(text, ":|%3a", RegexOptions.IgnoreCase)

                [
                    fst apart + anyFormOf text + "(?:@|%40)", credentialsMark
                    if separator.Success then
                        yield! alone 4 (text.Substring(separator.Index + separator.Length))
                    else
                        yield! alone 8 text
                ]

        let values =
            Regex.Split(parts.Rest, @"[?#&;]|%3f|%23", RegexOptions.IgnoreCase)
            |> List.ofArray
            |> List.collect (fun pair ->
                match pair.IndexOf '=' with
                | -1 when pair.Contains '/' -> []
                | position -> alone 8 (pair.Substring(position + 1)))

        [
            if parts.Rest.Length > 1 then anyFormOf parts.Rest, queryMark
            yield! credentials
            yield! values
        ]

    let private markKnownSecrets addresses (text: string) =
        addresses
        |> List.collect knownSecrets
        |> List.distinct
        |> List.sortByDescending (fun (pattern, _) -> pattern.Length)
        |> List.fold (fun (shown: string) (pattern, replacement: string) ->
            Regex.Replace(shown, pattern, replacement, RegexOptions.IgnoreCase)) text

    /// A text without the secrets of these addresses, wherever and however it quotes them.
    let withoutKnownSecrets addresses text = markKnownSecrets addresses text |> withoutMarks

    // A password can hold a quote, which otherwise ends an address in a text.
    let private credentialsInAddress = Regex(@"([a-z][a-z0-9+.\-]*://)[^\s/?#""<>]*@", options)
    // A malformed address can miss a slash.
    let private addressInText = Regex(@"(?:[a-z][a-z0-9+.\-]*://|(?:https?|wss?|ftp):/?)[^\s""'<>]+", options)
    let private credentialsInText = Regex(@"//[^\s""'<>/]+@", options)
    let private addressInPath = Regex(@"((?:https?|wss?|ftp):/+).*@", options)
    let private malformedHost = Regex(@"^([a-z0-9+.\-]*:/*[^/]*).*\z", options)
    let private word = Regex(@"[^\s""'<>|()]+", options)
    let private namedValue = Regex(@"(?:^|&)[\w.\-\[\]]+=.", options)
    let private fileName = Regex(@"\.[a-z]\w{0,11}\z", options)

    /// Shortens a word at a query or fragment, but only when the word is an address or a path.
    let private withoutQuery (text: string) =
        let isQuery (separator: Match) =
            let before = text.Substring(0, separator.Index)
            let after = text.Substring(separator.Index + separator.Length)
            let isFragment = separator.Value = "#" || separator.Value = "%23"

            namedValue.IsMatch after
            || (after <> "" && (fileName.IsMatch before || (before.Contains '/' && not (isFragment && after.StartsWith '/'))))

        match querySeparator.Matches text |> Seq.tryFind isQuery with
        | Some separator -> text.Substring(0, separator.Index)
        | None -> text

    /// Reduces every address in a message to its origin. A file address keeps its path.
    let redactAddresses (message: string) =
        let shorten (found: Match) =
            match Uri.TryCreate(found.Value, UriKind.Absolute) with
            | true, address when address.IsFile -> "file://" + addressInPath.Replace(fst (cut address.AbsolutePath), "$1")
            | true, address -> originOf address
            | _ -> malformedHost.Replace(withoutSecrets found.Value, "$1")

        let withoutCredentials = credentialsInAddress.Replace(message, "$1")
        let shortened = credentialsInText.Replace(addressInText.Replace(withoutCredentials, shorten), "//")
        word.Replace(shortened, fun found -> withoutQuery found.Value)

    let private leftOutNote = "(Parts of an address that can hold secrets were left out.)"

    /// Says once in a message that something was left out, when it was.
    let withNote isShortened (shown: string) =
        if isShortened && not (shown.Contains leftOutNote) then $"{shown} {leftOutNote}" else shown

    /// A message that keeps no secret of these addresses, nor of any other address. It says when it left something out.
    let hideSecretsOf addresses (message: string) =
        let shown = message |> markKnownSecrets addresses |> redactAddresses |> withoutMarks
        withNote (shown <> message) shown

    let hideSecrets message = hideSecretsOf [] message
