// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Transport

open System
open System.Threading

/// The effects the retry loop performs, each an argument: the loop holds no clock, no random source and no timer of
/// its own, so it runs against a virtual sleeper and a virtual clock in a test with no real waiting.
type RetryHost = {
    /// A monotonic clock: the time elapsed since some fixed origin. The loop reads it when a call starts and after each
    /// failed attempt, and measures the call's elapsed time as the difference.
    Clock: unit -> TimeSpan
    /// Pause for a span. Answers `false` when cancellation cut the pause short, and `true` when it ran its length.
    Sleep: TimeSpan -> Async<bool>
    /// A draw in [0, 1), the jitter source.
    Jitter: unit -> float
    /// Whether the caller has cancelled.
    IsCancelled: unit -> bool
}

/// The host over the system's clock, timer and random source, cancelled through a token.
module RetryHost =

    /// A timer pause takes a 32-bit millisecond count on both hosts, so a longer span is slept in slices.
    let rec private sleepMs (remaining: int64) : Async<unit> = async {
        if remaining > 0L then
            let slice = min remaining (int64 Int32.MaxValue)
            do! Async.Sleep(int slice)
            return! sleepMs (remaining - slice)
    }

    let private sleepUnlessCancelled (token: CancellationToken) (span: TimeSpan) : Async<bool> =
        if token.IsCancellationRequested then
            async.Return false
        else
            Async.FromContinuations(fun (resume, _, _) ->
                let settled = ref false

                let settle (ran: bool) =
                    if not settled.Value then
                        settled.Value <- true
                        resume ran

                let registration = token.Register(fun () -> settle false)

                Async.StartImmediate(
                    async {
                        do! sleepMs (RetryDecision.toMs span)
#if !FABLE_COMPILER
                        // A long-lived token keeps every registration until it is disposed; Fable's has no Dispose.
                        registration.Dispose()
#endif
                        settle true
                    },
                    token
                ))

    /// A clock that only runs forward on .NET (the system stopwatch). Under Fable it reads the wall clock, the one
    /// clock the BCL subset there offers, so a wall-clock step moves it.
    let private startClock () : unit -> TimeSpan =
#if FABLE_COMPILER
        let start = DateTime.UtcNow
        fun () -> DateTime.UtcNow - start
#else
        let stopwatch = Diagnostics.Stopwatch.StartNew()
        fun () -> stopwatch.Elapsed
#endif

    /// The system host: a clock started now (`startClock`), the system timer (a sleep ends early, answering `false`,
    /// when `token` is cancelled), the system random source, and `token` as the cancellation signal.
    let system (token: CancellationToken) : RetryHost =
        let random = Random()

        {
            Clock = startClock ()
            Sleep = sleepUnlessCancelled token
            Jitter = fun () -> random.NextDouble()
            IsCancelled = fun () -> token.IsCancellationRequested
        }

/// Why a call failed: the reason the loop stopped, the attempts it made, and the last attempt's error. `LastError` is
/// `None` only when the caller cancelled before the first attempt.
type RetryFailure = {
    Reason: StopReason
    Attempts: int
    LastError: TransportError option
}

/// The one retry loop: a thin driver over `RetryDecision.decide`.
module RetryLoop =

    /// Run `attempt` until it succeeds or the decision stops. `attempt` is handed the function it calls when a
    /// streaming response delivers a chunk to the caller; once that has happened the call is never retried. An
    /// exception from `attempt` is the attempt's `TransportError.Network` failure. Cancellation is read before every
    /// attempt and after every failure, and a sleep that cancellation cut short stops the loop. The call's elapsed time
    /// is measured on the host's clock from the moment `run` starts, against `deadline`.
    let run
        (host: RetryHost)
        (policy: RetryPolicy)
        (deadline: TimeSpan)
        (attempt: (unit -> unit) -> Async<Result<'T, TransportError>>)
        : Async<Result<'T, RetryFailure>> =
        let delivered = ref false
        let markDelivered () = delivered.Value <- true

        let stop reason attempts last =
            Error {
                Reason = reason
                Attempts = attempts
                LastError = last
            }

        let rec go (start: TimeSpan) (attemptsMade: int) (last: TransportError option) = async {
            if host.IsCancelled() then
                return stop StopReason.Cancelled attemptsMade last
            else
                let! result = async {
                    try
                        return! attempt markDelivered
                    with ex ->
                        return Error(TransportError.Network ex.Message)
                }

                let attemptsMade = attemptsMade + 1

                match result with
                | Ok value -> return Ok value
                | Error error ->
                    let input = {
                        Attempt = attemptsMade
                        Error = error
                        Elapsed = host.Clock() - start
                        Deadline = deadline
                        Jitter = host.Jitter()
                        Cancelled = host.IsCancelled()
                        ChunkDelivered = delivered.Value
                    }

                    match RetryDecision.decide policy input with
                    | RetryDecision.Stop reason -> return stop reason attemptsMade (Some error)
                    | RetryDecision.Wait wait ->
                        let! ran = host.Sleep wait

                        if ran then
                            return! go start attemptsMade (Some error)
                        else
                            return stop StopReason.Cancelled attemptsMade (Some error)
        }

        async { return! go (host.Clock()) 0 None }

/// One outbound HTTP call: the request, the idempotency key it is sent under, and its overall deadline.
type HttpCall = {
    Request: HttpRequest
    /// Sent as the `Idempotency-Key` header, the same value on every attempt, so a server that saw an earlier attempt
    /// can recognise the retry. `None` sends the request as it is.
    IdempotencyKey: string option
    /// The call's overall budget, from its start: no wait is begun that would end past it.
    Deadline: TimeSpan
}

/// Calls over an `IHttpTransport`, under a retry policy.
module HttpCall =

    /// The header the idempotency key travels in.
    [<Literal>]
    let IdempotencyKeyHeader = "Idempotency-Key"

    /// A call with no idempotency key and no deadline.
    let ofRequest (request: HttpRequest) : HttpCall = {
        Request = request
        IdempotencyKey = None
        Deadline = RetryDecision.longest
    }

    /// The request every attempt sends: built once, so every attempt carries the same key.
    let request (call: HttpCall) : HttpRequest =
        match call.IdempotencyKey with
        | Some key -> HttpRequest.withHeader IdempotencyKeyHeader key call.Request
        | None -> call.Request

    let private classify (response: HttpResponse) : Result<HttpResponse, TransportError> =
        if HttpResponse.isSuccess response then
            Ok response
        else
            Error(TransportError.classify response)

    /// Send the call, retrying under `policy`, and answer the whole response.
    let send
        (host: RetryHost)
        (policy: RetryPolicy)
        (transport: IHttpTransport)
        (call: HttpCall)
        : Async<Result<HttpResponse, RetryFailure>> =
        let request = request call

        RetryLoop.run host policy call.Deadline (fun _ -> async {
            let! response = transport.Send request
            return classify response
        })

    /// Send the call, retrying under `policy` until the response delivers its first chunk, and hand each chunk of a
    /// success body to `onChunk`. Once a chunk has been delivered the call is never retried. The answer is the
    /// response with its body emptied.
    let stream
        (host: RetryHost)
        (policy: RetryPolicy)
        (transport: IHttpTransport)
        (call: HttpCall)
        (onChunk: string -> unit)
        : Async<Result<HttpResponse, RetryFailure>> =
        let request = request call

        RetryLoop.run host policy call.Deadline (fun delivered -> async {
            let! response =
                transport.Stream(
                    request,
                    fun chunk ->
                        if chunk <> "" then
                            delivered ()
                            onChunk chunk
                )

            return classify response
        })

    /// `stream`, with the body read as an event stream: each completed event goes to `onEvent`.
    let events
        (host: RetryHost)
        (policy: RetryPolicy)
        (transport: IHttpTransport)
        (call: HttpCall)
        (onEvent: ServerEvent -> unit)
        : Async<Result<HttpResponse, RetryFailure>> =
        stream host policy transport call (EventStream.reader onEvent)
