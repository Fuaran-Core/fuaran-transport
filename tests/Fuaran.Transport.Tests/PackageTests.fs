// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The package as it ships, read from the nupkg the gate's pack stage writes, and the system host's real timer. .NET
/// only: they read files and wait on a real clock, which the shared cases never do.
module Fuaran.Transport.Tests.PackageTests

open System
open System.IO
open System.Diagnostics
open System.IO.Compression
open System.Threading
open System.Xml.Linq
open Fuaran.Transport
open Fuaran.Transport.Tests.Check

/// The dependency ceiling (DECISIONS.md D1): the package may depend on these, and on nothing else.
let private allowed = set [ "FSharp.Core"; "Fuaran.Core.Wire" ]

/// What it depends on today.
let private expected = set [ "FSharp.Core" ]

let rec private findRoot (dir: DirectoryInfo) : DirectoryInfo =
    if File.Exists(Path.Combine(dir.FullName, "Fuaran.Transport.slnx")) then
        dir
    else
        match dir.Parent with
        | null -> failwith "no Fuaran.Transport.slnx above the test's directory"
        | parent -> findRoot parent

/// An attribute's value; an element without it fails the case.
let private attribute (name: string) (element: XElement) : string =
    match element.Attribute(XName.Get name) with
    | null -> failwith $"<{element.Name.LocalName}> has no {name} attribute"
    | found -> found.Value

let private root = lazy (findRoot (DirectoryInfo AppContext.BaseDirectory))

/// The version `Directory.Build.props` declares.
let private version () =
    let props =
        XDocument.Load(Path.Combine(root.Value.FullName, "Directory.Build.props"))

    props.Descendants(XName.Get "Version")
    |> Seq.map _.Value.Trim()
    |> Seq.tryHead
    |> Option.defaultWith (fun () -> failwith "Directory.Build.props declares no <Version>")

/// The package the pack stage wrote: `artifacts/pack/Fuaran.Transport.<Version>.nupkg`. Absent, the case fails:
/// `pwsh ./run.ps1` packs before it tests.
let private nupkg () =
    let path =
        Path.Combine(root.Value.FullName, "artifacts", "pack", $"Fuaran.Transport.{version ()}.nupkg")

    if not (File.Exists path) then
        failwith $"no package at {path}: run the pack stage first (pwsh ./run.ps1 packs before it tests)"

    path

let private entries (path: string) : string list =
    use zip = ZipFile.OpenRead path
    [ for entry in zip.Entries -> entry.FullName ]

let private nuspec (path: string) : XDocument =
    use zip = ZipFile.OpenRead path

    let entry =
        zip.Entries |> Seq.find (fun e -> e.FullName = "Fuaran.Transport.nuspec")

    use stream = entry.Open()
    XDocument.Load stream

/// A property of a project as MSBuild evaluates it, read by `dotnet msbuild -getProperty` from the repository root, so
/// the SDK `global.json` pins evaluates it with `Directory.Build.props` applied. The test host's own MSBuild variables
/// are not handed down.
let private evaluated (project: string) (property: string) : string =
    let start =
        ProcessStartInfo(
            "dotnet",
            $"msbuild \"{project}\" -nologo -getProperty:{property}",
            WorkingDirectory = root.Value.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        )

    for key in List.ofSeq start.Environment.Keys do
        if key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) then
            start.Environment.Remove key |> ignore

    match Process.Start start with
    | null -> failwith $"dotnet msbuild did not start evaluating {project}"
    | run ->
        use run = run
        let output = run.StandardOutput.ReadToEnd()
        run.StandardError.ReadToEnd() |> ignore
        run.WaitForExit()

        if run.ExitCode <> 0 then
            failwith $"dotnet msbuild exited {run.ExitCode} evaluating {project}: {output}"

        output.Trim()

/// Every package id the nuspec declares a dependency on, in any target group.
let dependencyIds (spec: XDocument) : Set<string> =
    spec.Descendants()
    |> Seq.filter (fun e -> e.Name.LocalName = "dependency")
    |> Seq.map (attribute "id")
    |> Set.ofSeq

let cases: Case list = [
    case "the package depends on FSharp.Core and on nothing else"
    <| fun expect ->
        let ids = dependencyIds (nuspec (nupkg ()))
        expect (sprintf "dependencies %A go beyond the ceiling %A" ids allowed) (Set.isSubset ids allowed)
        equal expect "dependencies" expected ids

    case "the package ships its sources and project file under fable/"
    <| fun expect ->
        let shipped = entries (nupkg ()) |> Set.ofList

        let project =
            Path.Combine(root.Value.FullName, "src", "Fuaran.Transport", "Fuaran.Transport.fsproj")

        let compiled =
            XDocument.Load(project).Descendants(XName.Get "Compile")
            |> Seq.map (attribute "Include")
            |> List.ofSeq

        expect "the project compiles sources" (not compiled.IsEmpty)

        for file in "Fuaran.Transport.fsproj" :: compiled do
            expect $"fable/{file} is missing from the package" (shipped.Contains $"fable/{file}")

    case "the generated oracle project is not packable, and the pack holds the library alone"
    <| fun expect ->
        let oracle = Path.Combine("proofs", "oracle", "Custard.fsproj")
        equal expect "IsPackable of the oracle" "false" (evaluated oracle "IsPackable")

        let library = Path.Combine("src", "Fuaran.Transport", "Fuaran.Transport.fsproj")
        equal expect "IsPackable of the library" "true" (evaluated library "IsPackable")

        let packed =
            Directory.GetFiles(Path.Combine(root.Value.FullName, "artifacts", "pack"), "*.nupkg")
            |> Array.map (fun path -> FileInfo(path).Name)
            |> List.ofArray

        equal expect "the packages packed" [ $"Fuaran.Transport.{version ()}.nupkg" ] packed

    case "the decision's longest span is TimeSpan.MaxValue in whole milliseconds"
    <| fun expect ->
        equal expect "milliseconds" (int64 TimeSpan.MaxValue.TotalMilliseconds) RetryDecision.MaxMilliseconds
        expect "it is a span" (RetryDecision.longest <= TimeSpan.MaxValue)

    case "the system host's sleep runs its length, and ends early with false when cancelled"
    <| fun expect ->
        use source = new CancellationTokenSource()
        let host = RetryHost.system source.Token
        equal expect "a short sleep" true (Async.RunSynchronously(host.Sleep(TimeSpan.FromMilliseconds 1.0)))
        source.CancelAfter(TimeSpan.FromMilliseconds 50.0)
        let started = host.Clock()

        let ran =
            Async.RunSynchronously(host.Sleep(TimeSpan.FromMinutes 10.0), timeout = 60_000)

        equal expect "a cancelled sleep" false ran
        expect "the cancelled sleep ended early" (host.Clock() - started < TimeSpan.FromSeconds 30.0)
]
