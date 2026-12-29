namespace Percepta.Cli

open System.IO
open System.Text.RegularExpressions
open Percepta.Core

/// What may be said about the values on the command line. Any of them can be an address with a secret,
/// also when it is not a valid one, or stands where a path belongs.
module TypedAddress =

    let private isAddress = Regex(@"^[A-Za-z][A-Za-z0-9+.\-]*://", RegexOptions.Compiled)

    /// A name that stands on the disk is a path, whatever it looks like.
    let private isOnDisk root (value: string) =
        let path = Path.Combine(root, value)
        not (isAddress.IsMatch value) && (File.Exists path || Directory.Exists path)

    /// A message without the secrets of any typed value or other address. It says when it left something out.
    let hide root (args: string list) (message: string) =
        Addresses.hideSecretsOf (args |> List.filter (isOnDisk root >> not)) message

    let private outputOptions = [ "--out"; "--screenshots"; "--baselines" ]

    /// Why nothing can be written where an option says. An address there would become the name of a file.
    let unusableOutput (args: string list) =
        List.pairwise args
        |> List.tryFind (fun (name, value) -> List.contains name outputOptions && isAddress.IsMatch value)
        |> Option.map (fun (name, value) -> $"{name} needs a path, but got the address '{value}'. Nothing was run.")
