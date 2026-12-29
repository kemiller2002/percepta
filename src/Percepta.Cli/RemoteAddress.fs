namespace Percepta.Cli

open System.Text.RegularExpressions

/// The address of a Git remote as the name of a repository. Git accepts many shapes, and any of them can
/// hold a password or token. Only shapes that are understood completely are recorded.
module RemoteAddress =

    /// Stands in the evidence for a remote that is not understood. It never counts as the same repository.
    [<Literal>]
    let Unrecognised = "(The address of the Git remote was not recognised, so it was left out.)"

    /// What to do about it.
    [<Literal>]
    let Advice = "Set the remote to a usual address without a password or token (git remote set-url origin <address>), then run verify again."

    let private shape text = Regex(text, RegexOptions.Compiled ||| RegexOptions.IgnoreCase)
    let private host = @"(?:[\w.\-]+|\[[0-9a-f:.]+\])"
    let private user = @"[\w.+\-]+"
    // An `@` inside a path can be the end of a password, except at the start of a part, as in /@scope/app.
    let private safe = @"[\w.,+~()!$\-]|%(?!40|3a|3f|23|0|1|7f)[0-9a-f]{2}"
    let private part = $@"@?(?:{safe})*"
    let private path = $@"(?:/{part})+"
    let private secret = @"(?:[^@/?#\\\s]*@)?"
    let private query = @"(?:[?#][^@\\\s]*)?"

    // The groups of these shapes, put together, are the address without its secrets.
    let private web = shape $@"^(https?://){secret}({host}(?::\d+)?(?:/@?(?:{safe}|[;:&])*)+){query}\z"
    // Here an `@` cannot end a password: no `:` stands before it, and what follows does not look like a host.
    let private webWithAt =
        shape $@"^(https?://){secret}((?![^/]*/.*(?:@|%%40)[\w\-]+(?:\.[\w\-]+)*\.[a-z]{{2,}}/)(?:[\w\-]+\.[\w.\-]+)(?:/(?:{safe}|[;&@]|%%40)*)+){query}\z"
    let private secure = shape $@"^((?:ssh|git\+ssh|ssh\+git)://)(?:({user})(?::[^@/?#\\\s]*)?(@))?({host}(?::\d*)?{path})\z"
    let private anonymous = shape $@"^(git://{host}(?::\d+)?{path})\z"
    let private copied = shape $@"^(?!(?:https?|wss?|ftps?|file|ssh|git|persistent-https?):)((?:{user}@)?{host}:(?!//){part}(?:/{part})*)\z"
    let private copiedWithPort = shape $@"^(\[(?:{user}@)?[\w.\-]+(?::\d+)?\]:{part}(?:/{part})*)\z"
    // The profile before the `@` belongs to the user, not to the repository.
    let private codeCommit = shape $@"^(codecommit(?:::[a-z0-9\-]+)?://)(?:{user}@)?([\w.\-]+)\z"
    let private shared = shape $@"^(file://[\w.\-]+/[^@:]*)\z"
    let private relative = shape @"^([^@:]+)\z"
    let private rooted = shape @"^((?:/|\.\.?[/\\]|~/|[a-z]:[/\\]|\\\\|file://(?:localhost)?/).*)\z"

    // What a path cannot hold: a line break, a query, another address, or a user name where a host stands.
    let private notInPath =
        shape @"[\p{Cc}\p{Zl}\p{Zp}?]|%3f|#[^/\\]*=|\w{2}:[/\\]{2}|(?:^|[/\\])(?:https?|wss?|ftps?|ssh|git|file):[/\\]|^[/\\]{2}.*@"

    let private fileScheme = shape @"^file://(?:localhost(?=/))?"
    let private notInRelativePath = shape @"%3a|%40"

    let private gitHub = shape @"^(?:git@github\.com:|https?://github\.com/)"
    let private endsWithGit = shape @"\.git\z"

    /// The address without its secrets, or None when its shape is not known.
    let private withoutSecrets (remote: string) =
        let matching (known: Regex) =
            let found = known.Match remote
            if found.Success then Some(String.concat "" [ for group in Seq.skip 1 found.Groups -> group.Value ]) else None

        let isPath = not (notInPath.IsMatch(fileScheme.Replace(remote, "")))

        [ web; webWithAt; secure; anonymous; copied; copiedWithPort; codeCommit
          if isPath then
              shared
              rooted
              if not (notInRelativePath.IsMatch remote) then relative ]
        |> List.tryPick matching

    let private shorten (address: string) =
        gitHub.Replace(endsWithGit.Replace(address.TrimEnd '/', ""), "")

    /// The name of the repository behind a remote, or None when the shape of its address is not known.
    let repositoryOf (remote: string) =
        withoutSecrets (remote.Trim()) |> Option.map shorten |> Option.filter ((<>) "")

    /// Whether evidence names this repository. Earlier versions recorded the remote with a password or token.
    let isSame (named: string) (repository: string) =
        let withoutItsSecrets =
            withoutSecrets named |> Option.filter ((<>) named) |> Option.map shorten

        repository <> Unrecognised && (named = repository || withoutItsSecrets = Some repository)
