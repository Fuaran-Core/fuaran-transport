// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host. Every case list becomes one Expecto test per case; the shared lists run under Fable too
/// (Node/Main.fs), the package list on .NET only.
module Fuaran.Transport.Tests.Program

open Expecto
open Fuaran.Transport.Tests.Check

let private ofCases (label: string) (cases: Case list) =
    testList label [
        for c in cases ->
            testCase c.Name (fun () ->
                match c.Run() with
                | [] -> ()
                | failures -> failtestf "%s" (String.concat "\n" failures))
    ]

let private tests =
    testList "Fuaran.Transport" [
        ofCases "Errors" ErrorTests.cases
        ofCases "EventStream" EventStreamTests.cases
        ofCases "Decision" DecisionTests.cases
        ofCases "Loop" LoopTests.cases
        ofCases "Package" PackageTests.cases
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
