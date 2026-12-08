// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

// A consumer's own helper module of a common name, beside `open Fuaran.Transport`. Under Fable the library is compiled
// from its sources and `internal` is not enforced, so an internal module of the library is in scope for the consumer.
// This file is shaped as such a consumer: its own `Utf8` module, whose `decode` answers `string option`, then a module
// that opens `Fuaran.Transport` and calls `Utf8.decode`. If the library's internal helper were named `Utf8`, the call
// would resolve to it and this file would not compile under Fable (the Node runner's transpile fails).
namespace Fuaran.Transport.Tests.Collision

/// The consumer's own `Utf8`, with a different signature from any helper of the library.
module Utf8 =

    let decode (bytes: byte[]) : string option =
        if bytes.Length = 0 then
            None
        else
            Some(System.Text.Encoding.UTF8.GetString bytes)

module NameCollisionTests =

    open Fuaran.Transport
    open Fuaran.Transport.Tests.Check

    let cases: Case list = [
        case "a consumer's own Utf8 module is not shadowed by the library's internal helper" (fun expect ->
            let answer: string option = Utf8.decode [| 0x41uy |]
            equal expect "the consumer's decode" (Some "A") answer
            equal expect "the consumer's decode of nothing" None (Utf8.decode [||]))
    ]
