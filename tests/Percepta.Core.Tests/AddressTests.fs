/// What Percepta records and prints of an address. Every secret here is synthetic.
module Percepta.Core.Tests.AddressTests

open Percepta.Cli
open Percepta.Core.Addresses

let private hides text address =
    not ((hideSecretsOf [ address ] text).Contains "SECRET")

/// Holds when nothing is wrong, and otherwise prints what is.
let private noneOf wrong =
    wrong |> List.iter (printfn "     wrong: %A")
    List.isEmpty wrong

let private understood =
    [
        "https://github.com/a/b.git", "a/b"
        "git@github.com:a/b.git", "a/b"
        "https://user:SECRET@github.com/a/b.git", "a/b"
        "https://gitlab.example/@scope/b.git/", "https://gitlab.example/@scope/b"
        "https://user@dev.example:8443/a/_git/b%20c?token=SECRET", "https://dev.example:8443/a/_git/b%20c"
        "ssh://git@example.invalid:22/a/b.git", "ssh://git@example.invalid:22/a/b"
        "ssh://git:SECRET@example.invalid/~a/b", "ssh://git@example.invalid/~a/b"
        "ssh://alice@example.invalid/~/app", "ssh://alice@example.invalid/~/app"
        "ssh://git@example.invalid:/o/r", "ssh://git@example.invalid:/o/r"
        "alice@example.invalid:app", "alice@example.invalid:app"
        "[git@example.invalid:2222]:o/r.git", "[git@example.invalid:2222]:o/r"
        "[example.invalid:2222]:o/r", "[example.invalid:2222]:o/r"
        "https://bücher.example/o/r.git", "https://bücher.example/o/r"
        "https://h/a;b/c:d/e&f.git", "https://h/a;b/c:d/e&f"
        "https://user:SECRET@h.example/a@b/c%40d", "https://h.example/a@b/c%40d"
        "https://h.example/pkg@1.2.3/r", "https://h.example/pkg@1.2.3/r"
        "codecommit::us-east-1://my-repo", "codecommit::us-east-1://my-repo"
        "codecommit::us-east-1://SECRET@my-repo", "codecommit::us-east-1://my-repo"
        "codecommit://my-repo", "codecommit://my-repo"
        "git@example.invalid:group/a.b.git", "git@example.invalid:group/a.b"
        "git://example.invalid/a/b.git", "git://example.invalid/a/b"
        "/srv/git/a b@c.git", "/srv/git/a b@c"
        "../sibling.git", "../sibling"
        "file:///srv/git/a.git", "file:///srv/git/a"
        "C:/work/a.git", "C:/work/a"
        @"C:\work\a.git", @"C:\work\a"
        @"\\server\share\a.git", @"\\server\share\a"
        "file:///C:/repos/r", "file:///C:/repos/r"
        "file:///C:/repos/r.git", "file:///C:/repos/r"
        "file://server/share/r.git", "file://server/share/r"
        "~/r.git", "~/r"
        "r.git", "r"
        "repos/r", "repos/r"
        "..", ".."
        "../..", "../.."
        "/srv/R&D/r", "/srv/R&D/r"
        "/srv/anna's/r", "/srv/anna's/r"
        "/srv/k=v/r", "/srv/k=v/r"
        "/srv/[a]/{b}/r", "/srv/[a]/{b}/r"
        "/srv/a:b/r", "/srv/a:b/r"
        "/srv/a:b@c/r", "/srv/a:b@c/r"
        "/srv/50%/r%20x", "/srv/50%/r%20x"
        "/srv/C#/r", "/srv/C#/r"
        "./r & s", "./r & s"
        @"D:\R&D [x]\r", @"D:\R&D [x]\r"
    ]

/// What versions before this rule recorded of a remote.
let private recordedEarlier (remote: string) =
    let trimmed = remote.Trim().TrimEnd('/')
    let withoutGit = if trimmed.EndsWith ".git" then trimmed.Substring(0, trimmed.Length - 4) else trimmed

    [ "git@github.com:"; "https://github.com/"; "http://github.com/" ]
    |> List.tryFind (fun (start: string) -> withoutGit.StartsWith start)
    |> Option.map (fun start -> withoutGit.Substring start.Length)
    |> Option.defaultValue withoutGit

let private notUnderstood =
    [
        "https::https://user:SECRET@h/a"
        "ssh://git@h/a?token=SECRET"
        "git://h/a?token=SECRET"
        "file:///srv/a?token=SECRET"
        "/srv/a?token=SECRET"
        "/srv/a#token=SECRET"
        "ftp://SECRET@h/a"
        "persistent-https://SECRET@h/a"
        "https://user:SE/CRET@h/a"
        "https://user:12/SECRET@h/a"
        "https://user:SECRET#1@h/a"
        "https://user:12/SECRET?1@h/a"
        "https://user:SECRET?1@h/a"
        "https:/user:SECRET@h/a"
        "https:/SECRET@h/a"
        "https:SECRET@h/a"
        "https:SECRET"
        @"https:\\user:SECRET@h\a"
        "https://user%3ASECRET%40h/a"
        "https://h/user%3ASECRET%40h/a"
        "user:SECRET@h:a"
        "user:SECRET@h/a"
        "https://user:SEC\nRET@h/a"
        "https://h.example/user:SECRET@h/a"
        "https://user/SECRET@h/a"
        "https://user.name/SECRET@h.example/a"
        "https://user.name:12/SECRET@h.example/a"
        "https://h/a&token=SECRET"
        "ssh://user:12/SECRET@h/a"
        "ssh://user%3ASECRET@h/a"
        "git://user:SECRET@h/a"
        "[user:SECRET@h:22]:a"
        "codecommit::us-east-1://user:SECRET@r"
        "codecommit::us-east-1://r?token=SECRET"
        "//user:SECRET@h/a"
        @"\\user:SECRET@h\a"
        "file://user:SECRET@h/a"
        "file://user/SECRET@h/a"
        "file:////user:SECRET@h/a"
        "file://server/a?token=SECRET"
        "/https://user:SECRET@h/a"
        "../https:/user:SECRET@h/a"
        "/srv/a%3Ftoken=SECRET"
        "/srv/a\nSECRET"
        "repos/r?token=SECRET"
        "repos/r#token=SECRET"
        "user%3ASECRET%40h/a"
        "/"
        ".git"
        "https://h/a\nSECRET"
        "git@h:a\nSECRET"
        "ext::sh -c SECRET"
        ""
    ]

let all =
    [
        "addresses in messages keep only their origin", (
            redactAddresses "at https://me:pw@example.invalid:8443/path/token?key=1#x and file:///work/index.html?key=1#x" =
                "at https://example.invalid:8443 and file:///work/index.html")

        "messages lose whatever follows ? or #, also outside a whole address", (
            redactAddresses "missing: /work/index.html?key=1#x (Parameter 'a%3Fkey=2')" = "missing: /work/index.html (Parameter 'a')")

        "an address as typed keeps neither its credentials nor its query, valid or not", (
            [ "https://me:p/w@example.invalid/a?key=1"; "http:/me:pw@example.invalid/a#x"; "https//me:pw@example.invalid/a%3fkey"; "dist/@scope/a.html?key=1" ]
            |> List.map withoutSecrets = [ "https://example.invalid/a"; "http:/example.invalid/a"; "https//example.invalid/a"; "dist/@scope/a.html" ])

        "credentials before a host are taken out without a scheme too, but a folder name keeps its @", (
            [ "me:pw@host/x.json"; "pw@host/x.json"; "me:p/w@host/x"; @"http:\me:pw@host\x"; "HTTPS:me:pw@host"; "@scope/a.js"; "C:/work/a.js"; @"C:\work\a@2x.png" ]
            |> List.map withoutSecrets = [ "host/x.json"; "host/x.json"; "me:host/x"; @"http:\host\x"; "HTTPS:host"; "@scope/a.js"; "C:/work/a.js"; @"C:\work\a@2x.png" ])

        "the parts that an address loses are named", (
            [ "https://me:pw@h/a?k=1#x"; "a%3Fk=1%23x"; "a#x?y"; "https://h/a"; "pw@h" ]
            |> List.map leftOutOf = [ [ "user name and password"; "query"; "fragment" ]; [ "query"; "fragment" ]; [ "fragment" ]; []; [ "user name and password" ] ])

        "malformed addresses inside a message keep no secret", (
            [ "at http://me:pw@[bad/p?k=1 now"; "/w/http:/me:pw@[bad now"; "/w/https//me:pw@h/x now"; "http:me:pw@[h now"; "git@example.invalid and @scope/a stay" ]
            |> List.map redactAddresses |> List.forall (fun shown -> not (shown.Contains "pw") && not (shown.Contains "k=1") && (shown.EndsWith " now" || shown.EndsWith " stay")))

        "a message says once that something was left out, and only when it was", (
            let once = hideSecrets "see https://h/a?k=1"
            once.StartsWith "see https://h (Parts of an address" && hideSecrets once = once && hideSecrets "see /work/a.js" = "see /work/a.js")

        "a valid address loses only its real user name and password", (
            [ "http://127.0.0.1:9/@scope/app/"; "http://127.0.0.1:9/pkg@1.2.3/"; "http://me:pw@h/@scope/a@1/"; "file:///sub/a@b/"; "/work/a@b"; "http://h/a%3Fb" ]
            |> List.map withoutSecrets
            |> (=) [ "http://127.0.0.1:9/@scope/app/"; "http://127.0.0.1:9/pkg@1.2.3/"; "http://h/@scope/a@1/"; "file:///sub/a@b/"; "/work/a@b"; "http://h/a%3Fb" ]
            && List.isEmpty (leftOutOf "http://127.0.0.1:9/pkg@1.2.3/"))

        "an address with nothing before its @ loses no user name", (
            withoutSecrets "http://@h/a" = "http://h/a" && List.isEmpty (leftOutOf "http://@h/a") && List.isEmpty (leftOutOf "http://:@h/a"))

        "text that is no valid address loses everything before its last @", (
            [ "http://user:SE#CRET@h/a"; "http://user:SE?CRET@h/a"; "user:SE?CRET@h/a"; "http://user%3ASECRET%40h/a"; "user%3ASECRET%40h/a"; "http://user:SE\nCRET@[h/a"; "http://user:SECRET@[bad" ]
            |> List.forall (fun address -> not ((withoutSecrets address).Contains "SE") && not ((withoutSecrets address).Contains "CRET")))

        "a known secret is found however a text quotes it", (
            [
                "at http://user:a'SECRETVALUE@h/ now", "http://user:a'SECRETVALUE@h/"
                "at http://user:a%27SECRETVALUE@h/ now", "http://user:a'SECRETVALUE@h/"
                "the password a'SECRETVALUE is wrong", "http://user:a%27SECRETVALUE@h/"
                "user%3aSECRETVALUE%40h", "http://user:SECRETVALUE@h/"
                "bad SECRET", "http://user:SECRET@h/"
                "no session for SECRETVALUE", "http://h/a?k=1&token=SECRETVALUE"
                "no session for SECRETVALUE", "http://h/a#token=SECRETVALUE"
                "/w/a b.json?key=1 SECRET", "a b.json?key=1 SECRET"
                "SECRETVALUE", "http://user:SECRET\nVALUE@h/"
                "/w/user:a/SECRET@h", "user:a//SECRET@h"
            ]
            |> List.forall (fun (text, address) -> hides text address))

        "taking out one secret does not show another in the same address", (
            [
                "http://user:SECRETVALUE@h/", "at http://api.invalid/login?pw=SECRETVALUE&session=OTHER now"
                "http://user:SECRETVALUE@h/", "at http://SECRETVALUE:OTHER@api.invalid/ now"
                "http://user:SECRETVALUE@h/", "at http://other:SECRETVALUEOTHER@api.invalid/ now"
                "http://user:SECRETVALUE@h/", "at http://OTHER:user:SECRETVALUE@api.invalid/ now"
                "http://h/?token=SECRETVALUE", "at http://api.invalid?token=SECRETVALUE&session=OTHER now"
                "http://h/?token=SECRETVALUE", "at http://api.invalid/a?b=OTHER&token=SECRETVALUE now"
            ]
            |> List.forall (fun (address, text) -> (hideSecretsOf [ address ] text).StartsWith "at http://api.invalid now")
            && not ((hideSecretsOf [ "http://h/?token=SECRETVALUE" ] "at '?token=SECRETVALUE-OTHER now").Contains "OTHER"))

        "a placeholder never reaches the reader", (
            withoutKnownSecrets [ "http://user:SECRETVALUE@h/?k=SECRETVALUE" ] "SECRETVALUE, user:SECRETVALUE@h and x?k=SECRETVALUE" = "[left out], h and x"
            && (hideSecretsOf [ "http://user:SECRET!!@h/?k=OTHERVALUE" ] "no SECRET!!OTHERVALUE here").StartsWith "no [left out][left out] here")

        "an unknown password with a quote is found inside its address", (
            redactAddresses "at http://user:a'SECRET@h/x now" = "at http://h now")

        "words that are no address stay whole", (
            [ "yes #3"; "answer?yes"; "blocker target '#panel' is missing"; "issue#3 in C#"; "/work/C#/app/index.html"; "a@b.c wrote 'ok?'"; "ratio 3/4 #1" ]
            |> List.forall (fun text -> hideSecretsOf [ "http://user:pw@h/"; "index.html?a=yes" ] text = text))

        "a remote is recorded only in a shape that is understood", (
            understood |> List.filter (fun (remote, name) -> RemoteAddress.repositoryOf remote <> Some name) |> noneOf)

        "NEGATIVE CONTROL: any other remote is not recorded", (
            notUnderstood |> List.filter (fun remote -> (RemoteAddress.repositoryOf remote).IsSome) |> noneOf)

        "evidence that names an ordinary remote, with or without its secrets, is for the same repository", (
            understood
            |> List.filter (fun (remote, name) -> not (List.forall (fun named -> RemoteAddress.isSame named name) [ name; recordedEarlier remote ]))
            |> noneOf)

        "NEGATIVE CONTROL: remotes that differ in more than a secret are different repositories", (
            let names = understood |> List.map snd |> List.distinct

            List.allPairs names names
            |> List.filter (fun (left, right) -> left <> right && RemoteAddress.isSame left right)
            |> noneOf
            && [ "alice@host:app", "bob@host:app"; "ssh://alice@host/~/app", "ssh://bob@host/~/app"; "alice@host:app", "host:app"; "a.git.git", "a" ]
               |> List.filter (fun (left, right) ->
                   match RemoteAddress.repositoryOf left, RemoteAddress.repositoryOf right with
                   | Some one, Some other -> RemoteAddress.isSame one other || RemoteAddress.isSame other one
                   | _ -> true)
               |> noneOf)

        "NEGATIVE CONTROL: remotes that are not understood are never the same repository", (
            not (RemoteAddress.isSame RemoteAddress.Unrecognised RemoteAddress.Unrecognised)
            && notUnderstood |> List.forall (fun remote -> not (RemoteAddress.isSame remote RemoteAddress.Unrecognised) && not (RemoteAddress.isSame remote "a/b")))
    ]
