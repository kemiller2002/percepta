namespace Percepta.Adapter.Playwright

open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Percepta.Core

/// The private temporary folder of one run. It holds the browser's network log, with whole
/// addresses, and one copy of each content that the page's files have.
module PrivateFolder =

    /// The run cannot go on without its temporary folder. The message says what to do.
    exception Unusable of message: string with
        override this.Message = this.message

    type Folder =
        private
            {
                Root: string
                Copies: ConcurrentDictionary<string, Lazy<string>>
            }

    let networkLog folder = Path.Combine(folder.Root, "network.json")

    let private isFileFault (fault: exn) =
        fault :? IOException || fault :? UnauthorizedAccessException

    let private unusable doing (fault: exn) =
        Unusable
            $"The temporary folder {Path.GetTempPath()} cannot be used: {doing} failed ({fault.Message.TrimEnd '.'}). It must exist, be writable and have room for the page's files. Free some space there, or set TMPDIR (TEMP on Windows) to another folder."

    /// Raises when nothing can be written to the folder, whatever the reason.
    let check folder =
        let probe = Path.Combine(folder.Root, "probe")

        try
            File.WriteAllBytes(probe, Array.zeroCreate 65536)
            File.Delete probe
        with fault when isFileFault fault ->
            raise (unusable "writing a file" fault)

    /// The browser can still add a file, so an attempt that fails is repeated.
    let rec private remove attempts folder =
        try
            if Directory.Exists folder.Root then
                Directory.Delete(folder.Root, true)
        with fault when isFileFault fault ->
            if attempts > 1 then
                Thread.Sleep 50
                remove (attempts - 1) folder

    let private create () =
        try
            {
                Root = (Directory.CreateTempSubdirectory "percepta-run-").FullName
                Copies = ConcurrentDictionary()
            }
        with
        // .NET reports a missing parent folder as a missing file.
        | fault when isFileFault fault -> raise (unusable "making a folder" fault)

    /// A new folder that goes away when it is disposed, and when the run is stopped by a signal.
    let start () =
        let folder = create ()

        let signals =
            [ PosixSignal.SIGINT; PosixSignal.SIGTERM; PosixSignal.SIGHUP ]
            |> List.map (fun signal -> PosixSignalRegistration.Create(signal, (fun _ -> remove 5 folder)))

        let cleaning =
            { new IDisposable with
                member _.Dispose() =
                    signals |> List.iter _.Dispose()
                    remove 5 folder }

        folder, cleaning

    /// The browser decides by its extension what a file is. An extension of anything but plain letters
    /// and digits means nothing to it, and could change the copy's address.
    let private plainExtension (path: string) =
        let extension = Path.GetExtension(path).TrimStart '.'

        if extension <> "" && extension.Length <= 16 && extension |> Seq.forall Char.IsAsciiLetterOrDigit then
            "." + extension
        else
            ""

    /// The copy of this content, made once however often the page asks for it.
    let copyOf folder (path: string) (content: byte array) =
        let digest = EvidenceEnvelope.sha256Bytes content
        let name = digest + plainExtension path

        let make () =
            let copy = Path.Combine(folder.Root, name)

            try
                File.WriteAllBytes(copy, content)
                copy
            with fault ->
                // .NET has other names for some of these, such as a file that is larger than allowed.
                File.Delete copy
                raise (unusable $"copying {Path.GetFileName path} for the browser" fault)

        folder.Copies.GetOrAdd(name, (fun _ -> lazy (make ()))).Value, digest
