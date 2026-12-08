// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Node runner: the shared cases under Fable. A failure ends in an uncaught exception, so the process exits
/// non-zero.
module Fuaran.Transport.Tests.NodeMain

open Fuaran.Transport.Tests.Check

let private failed =
    runAll "errors" ErrorTests.cases
    + runAll "event-stream" EventStreamTests.cases
    + runAll "decision" DecisionTests.cases
    + runAll "loop" LoopTests.cases
    + runAll "bytes" BytesTests.cases
    + runAll "name-collision" Fuaran.Transport.Tests.Collision.NameCollisionTests.cases
    + runAll "proofs-oracle" RetryDifferential.cases

if failed > 0 then
    failwithf "%d case(s) failed under Fable" failed

printfn "fable: every shared case passed"
