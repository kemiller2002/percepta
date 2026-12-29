namespace Percepta.Cli

open System
open System.Diagnostics
open System.IO
open System.Text
open Percepta.Core
open Percepta.Core.EvidenceEnvelope
open Percepta.Core.LoadedFiles

/// What a commit holds, and whether a file on the disk is the commit's own.
module GitSource =

    type private Entry = { Mode: string; Object: string }

    type Source =
        private
            {
                Root: string
                Revision: string
                Entries: Map<string, Entry>
            }

    /// Where a path leads inside the commit, after its links and submodules.
    type private Found =
        | Held of Source * path: string * blob: string
        | NotHeld of reason: string

    let private largestLinkCount = 40

    let runBytes root arguments =
        try
            // A replacement object is a local setting. It must not stand in for what the commit holds.
            let start =
                ProcessStartInfo(
                    "git",
                    WorkingDirectory = root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                )

            // Git LFS then answers with its pointer instead of downloading the content.
            start.Environment["GIT_LFS_SKIP_SMUDGE"] <- "1"
            "--no-replace-objects" :: arguments |> List.iter start.ArgumentList.Add

            use child = Process.Start start
            let error = child.StandardError.ReadToEndAsync()
            use output = new MemoryStream()
            child.StandardOutput.BaseStream.CopyTo output
            child.WaitForExit()
            if child.ExitCode = 0 then Ok(output.ToArray()) else Error(error.Result.Trim())
        with ex ->
            Error ex.Message

    let run root arguments =
        runBytes root arguments |> Result.map (fun bytes -> Encoding.UTF8.GetString(bytes).Trim())

    let topLevel root = run root [ "rev-parse"; "--show-toplevel" ]

    /// An entry whose name is not UTF-8 is left out, so nothing can be mistaken for it.
    let private parseEntry (bytes: byte array) =
        let separator = Array.IndexOf(bytes, byte '\t')

        if separator < 0 then
            None
        else
            match Encoding.ASCII.GetString(bytes, 0, separator).Split ' ', strictText bytes[separator + 1 ..] with
            | [| mode; _; name |], Some path -> Some(path, { Mode = mode; Object = name })
            | _ -> None

    let private splitAtZero (bytes: byte array) =
        let rec next start found =
            match Array.IndexOf(bytes, 0uy, start) with
            | -1 -> List.rev found
            | stop -> next (stop + 1) (bytes[start .. stop - 1] :: found)

        next 0 []

    let openRevision root revision =
        runBytes root [ "ls-tree"; "-r"; "-z"; "--full-tree"; revision ]
        |> Result.map (fun listing ->
            {
                Root = root
                Revision = revision
                Entries = splitAtZero listing |> List.choose parseEntry |> Map.ofList
            })

    let private blob source name =
        runBytes source.Root [ "cat-file"; "blob"; name ] |> Result.toOption

    /// Applies `.` and `..`. None when the path climbs above the root.
    let private normalize (parts: string list) =
        let rec apply (kept: string list) remaining =
            match remaining, kept with
            | [], _ -> Some(List.rev kept)
            | (""
              | ".") :: rest, _ -> apply kept rest
            | ".." :: _, [] -> None
            | ".." :: rest, _ :: above -> apply above rest
            | part :: rest, _ -> apply (part :: kept) rest

        apply [] parts

    let private split (path: string) = path.Split '/' |> List.ofArray

    let rec private find source linksLeft (parts: string list) =
        let rec walk (before: string list) remaining =
            match remaining with
            | [] -> NotHeld "is not a file in the commit"
            | part :: rest ->
                let here = before @ [ part ]
                let path = String.concat "/" here

                match Map.tryFind path source.Entries, rest with
                | None, [] -> NotHeld "is not in the commit. Commit it"
                | None, _ -> walk here rest
                | Some { Mode = "120000" }, _ when linksLeft = 0 -> NotHeld "is behind too many links"
                | Some { Mode = "120000"; Object = name }, _ ->
                    match blob source name |> Option.bind strictText with
                    | Some target when not (target.StartsWith '/') ->
                        match normalize (before @ split target @ rest) with
                        | Some resolved -> find source (linksLeft - 1) resolved
                        | None -> NotHeld "is behind a link that leaves the repository"
                    | Some _ -> NotHeld "is behind a link that leaves the repository, because it is an absolute path"
                    | None -> NotHeld "is behind a link that cannot be read"
                | Some { Mode = "160000"; Object = commit }, _ :: _ -> inSubmodule path commit rest
                | Some { Mode = "160000" }, [] -> NotHeld "is a submodule, not a file"
                | Some { Mode = mode; Object = name }, [] when mode.StartsWith("100", StringComparison.Ordinal) ->
                    Held(source, path, name)
                | Some _, _ -> NotHeld "is not a regular file in the commit"

        and inSubmodule path commit rest =
            let root = Path.Combine(source.Root, path)
            let marker = Path.Combine(root, ".git")

            if not (File.Exists marker || Directory.Exists marker) then
                NotHeld $"is in the submodule {path}, which is not set up here. Run 'git submodule update --init'"
            else
                match openRevision root commit with
                | Ok inner -> find inner linksLeft rest
                | Error _ -> NotHeld $"is in the submodule {path}, which does not have the commit that the repository names"

        walk [] parts

    /// The bytes Git itself would check out: line endings, `ident` and other filters applied.
    let private checkedOut source path name =
        let filtered = [ "cat-file"; "--filters"; $"--path={path}"; name ]

        match runBytes source.Root ($"--attr-source={source.Revision}" :: filtered) with
        | Ok bytes -> Some bytes
        // Git before 2.41 reads the attributes from the working tree only.
        | Error _ -> runBytes source.Root filtered |> Result.toOption

    let private largeFileDigest (content: byte array) =
        if content.Length > 1024 then
            None
        else
            strictText content
            |> Option.filter _.StartsWith("version https://git-lfs.github.com/spec/v1\n", StringComparison.Ordinal)
            |> Option.bind (fun pointer ->
                pointer.Split '\n'
                |> Array.tryFind _.StartsWith("oid sha256:", StringComparison.Ordinal)
                |> Option.map _.Substring("oid sha256:".Length))

    let private withoutReturns = Array.filter ((<>) (byte '\r'))

    let private whyDifferent source path name (committed: byte array) onDisk digest =
        let hasOnly (text: byte array option) = text |> Option.exists (fun bytes -> sha256Bytes bytes = digest)
        let linkText = source.Entries |> Map.exists (fun _ entry -> entry.Mode = "120000" && hasOnly (blob source entry.Object))

        let onlyEndings =
            onDisk
            |> Option.exists (fun bytes ->
                sha256Bytes bytes = digest && withoutReturns bytes = withoutReturns committed)

        if (largeFileDigest committed).IsSome then
            "differs from the file that the commit names in Git LFS. Run 'git lfs pull', or commit the change"
        elif onlyEndings then
            "differs from the commit in its line endings only. Check out the file again, or commit it with a .gitattributes rule"
        elif linkText then
            "is a link that was checked out as a text file. Turn on core.symlinks and check it out again"
        else
            "differs from the commit. It has uncommitted changes, or a build or tool changed it"

    type Comparison =
        /// The same bytes as in the commit, or absent from both.
        | Same
        /// The commit's file, after Git changed its content on the way to the disk.
        | Converted of how: string
        | Different of reason: string

    /// Compares a file with the commit. `digest` is the content used, None when there was none.
    let compare source outcome (digest: string option) (path: string) =
        let absent = if outcome = Loaded then Different "could not be read as a file" else Same

        match find source largestLinkCount (split path), digest with
        | NotHeld _, None -> absent
        | NotHeld reason, Some _ -> Different reason
        | Held _, None -> Different "is in the commit but missing here, or could not be read as a file"
        | Held(holder, inner, name), Some used ->
            match blob holder name with
            | None -> Different "cannot be read from the commit"
            | Some content when sha256Bytes content = used ->
                if (largeFileDigest content).IsSome then
                    Different "is only a Git LFS pointer here, not the file itself. Run 'git lfs pull'"
                else
                    Same
            | Some content when largeFileDigest content = Some used -> Converted "lfs"
            | Some content when checkedOut holder inner name |> Option.exists (fun bytes -> sha256Bytes bytes = used) ->
                Converted "checkout"
            | Some content ->
                let onDisk =
                    try
                        Some(File.ReadAllBytes(Path.Combine(source.Root, path)))
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> None

                Different(whyDifferent source inner name content onDisk used)
