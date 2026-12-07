// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The virtual host and the scripted transport the loop's cases run against: a clock that moves only when a sleep or
/// an attempt moves it, a sleeper that records each wait and returns at once, and a transport that answers from a
/// script. Nothing here waits on a real clock, so every case completes synchronously on both hosts.
module Fuaran.Transport.Tests.Virtual

open System
open Fuaran.Transport

/// A virtual clock, sleeper, jitter source and cancellation flag.
type VirtualHost() =
    let mutable now = TimeSpan.Zero
    let waits = ResizeArray<TimeSpan>()

    /// The time on the virtual clock.
    member _.Now = now

    /// Move the virtual clock on.
    member _.Advance(span: TimeSpan) = now <- now + span

    /// Every wait the loop asked for, in order.
    member _.Waits = List.ofSeq waits

    /// The draw the jitter source answers.
    member val JitterDraw = 0.0 with get, set

    /// Whether the caller has cancelled.
    member val Cancelled = false with get, set

    /// When set, a sleep is cut short by cancellation: it records its wait, sets `Cancelled` and answers false.
    member val CancelDuringSleep = false with get, set

    /// When set, a sleep answers false, as a cut-short sleep does, and leaves `Cancelled` as it is: the sleep's own
    /// answer is what the loop must stop on.
    member val SleepCutShort = false with get, set

    /// The host the loop is handed.
    member this.Host: RetryHost = {
        Clock = fun () -> now
        Sleep =
            fun span ->
                waits.Add span

                if this.CancelDuringSleep then
                    this.Cancelled <- true
                    async.Return false
                elif this.SleepCutShort then
                    async.Return false
                else
                    now <- now + span
                    async.Return true
        Jitter = fun () -> this.JitterDraw
        IsCancelled = fun () -> this.Cancelled
    }

/// What one scripted attempt does.
type Step =
    /// Answer this response; a streamed success body is delivered as one chunk.
    | Respond of HttpResponse
    /// Raise, as a transport does when no response arrives.
    | Fail of message: string
    /// Deliver these chunks of a success body, then raise, as a transport does when a body is cut off.
    | CutOff of chunks: string list * message: string

/// A transport that plays a script, one step per attempt, and records every request it was sent. Each attempt moves
/// the virtual clock on by `attemptCost`.
type ScriptedTransport(host: VirtualHost, script: Step list, attemptCost: TimeSpan) =
    let mutable remaining = script
    let requests = ResizeArray<HttpRequest>()

    let next (request: HttpRequest) =
        requests.Add request
        host.Advance attemptCost

        match remaining with
        | step :: rest ->
            remaining <- rest
            step
        | [] -> failwith "the script has no step for this attempt"

    /// Every request sent, in order.
    member _.Requests = List.ofSeq requests

    interface IHttpTransport with
        member _.Send request = async {
            match next request with
            | Respond response -> return response
            | Fail message
            | CutOff(_, message) -> return failwith message
        }

        member _.Stream(request, onChunk) = async {
            match next request with
            | Respond response when HttpResponse.isSuccess response ->
                if response.Body <> "" then
                    onChunk response.Body

                return { response with Body = "" }
            | Respond response -> return response
            | Fail message -> return failwith message
            | CutOff(chunks, message) ->
                for chunk in chunks do
                    onChunk chunk

                return failwith message
        }

        member _.SendBytes _ = async { return failwith "the script plays text bodies: it sends no byte body" }

        member _.StreamBytes _ = async { return failwith "the script plays text bodies: it streams no byte body" }

/// A response with a status, headers and body.
let response (status: int) (headers: (string * string) list) (body: string) : HttpResponse = {
    StatusCode = status
    Headers = headers
    Body = body
}

/// A computation run to completion on the current thread. Every computation the cases run completes synchronously
/// (the virtual sleeper and the scripted transport never wait), so this needs no blocking wait on either host.
let runNow (computation: Async<'T>) : 'T =
    let result = ref None

    Async.StartImmediate(
        async {
            let! value = computation
            result.Value <- Some value
        }
    )

    match result.Value with
    | Some value -> value
    | None -> failwith "the computation did not complete synchronously"
