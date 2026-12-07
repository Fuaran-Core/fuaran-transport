// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The one retry loop, one named case per rule, each against the virtual sleeper: no case waits on a real clock.
module Fuaran.Transport.Tests.LoopTests

open System
open Fuaran.Transport
open Fuaran.Transport.Tests.Check
open Fuaran.Transport.Tests.Virtual

let private ms (n: float) = TimeSpan.FromMilliseconds n

let private policy: RetryPolicy = {
    MaxAttempts = 4
    InitialBackoff = ms 100.0
    MaxBackoff = ms 1000.0
    RateLimitFloor = None
}

let private ok = response 200 [ "X-Request-Id", "r-1" ] "done"
let private unavailable = response 503 [] "busy"

let private call: HttpCall =
    HttpCall.ofRequest (HttpRequest.post "/v1/things" [ "Authorization", "Bearer t" ] "{}")

/// Send `call` over a script on a fresh virtual host, with the top jitter draw so each wait is the full backoff.
let private sendScripted (configure: VirtualHost -> unit) (call: HttpCall) (cost: TimeSpan) (script: Step list) =
    let host = VirtualHost(JitterDraw = 1.0)
    configure host
    let transport = ScriptedTransport(host, script, cost)
    let result = runNow (HttpCall.send host.Host policy transport call)
    host, transport, result

let private failure (result: Result<HttpResponse, RetryFailure>) : RetryFailure option =
    match result with
    | Error f -> Some f
    | Ok _ -> None

let cases: Case list = [
    case "a success after transient failures is answered, with the backoff doubling between attempts"
    <| fun expect ->
        let host, transport, result =
            sendScripted ignore call TimeSpan.Zero [ Respond unavailable; Fail "reset"; Respond ok ]

        equal expect "result" (Ok ok) result
        equal expect "waits" [ ms 100.0; ms 200.0 ] host.Waits
        equal expect "attempts" 3 transport.Requests.Length

    case "a permanent failure is answered at once, unretried"
    <| fun expect ->
        let host, transport, result =
            sendScripted ignore call TimeSpan.Zero [ Respond(response 404 [] "gone") ]

        equal
            expect
            "failure"
            (Some {
                Reason = StopReason.NotRetryable
                Attempts = 1
                LastError = Some(TransportError.Permanent(response 404 [] "gone"))
            })
            (failure result)

        equal expect "no wait" [] host.Waits
        equal expect "attempts" 1 transport.Requests.Length

    case "attempts are bounded by the policy"
    <| fun expect ->
        let host, transport, result =
            sendScripted ignore call TimeSpan.Zero (List.replicate 4 (Respond unavailable))

        equal expect "reason" (Some StopReason.AttemptsExhausted) (failure result |> Option.map _.Reason)
        equal expect "attempts" 4 transport.Requests.Length
        equal expect "waits" [ ms 100.0; ms 200.0; ms 400.0 ] host.Waits

    case "rule 1: the loop honours the server's retry-after"
    <| fun expect ->
        let throttled = response 429 [ "Retry-After", "7" ] "slow down"

        let host, transport, result =
            sendScripted ignore call TimeSpan.Zero [ Respond throttled; Respond ok ]

        equal expect "result" (Ok ok) result
        equal expect "the wait is the server's" [ TimeSpan.FromSeconds 7.0 ] host.Waits
        equal expect "attempts" 2 transport.Requests.Length

    case "rule 2: the loop stops when cancelled before an attempt"
    <| fun expect ->
        let host, transport, result =
            sendScripted (fun host -> host.Cancelled <- true) call TimeSpan.Zero [ Respond ok ]

        equal
            expect
            "failure"
            (Some {
                Reason = StopReason.Cancelled
                Attempts = 0
                LastError = None
            })
            (failure result)

        equal expect "no attempt" 0 transport.Requests.Length
        equal expect "no wait" [] host.Waits

    case "rule 2: the loop stops when cancelled during a sleep"
    <| fun expect ->
        let host, transport, result =
            sendScripted (fun host -> host.CancelDuringSleep <- true) call TimeSpan.Zero [
                Respond unavailable
                Respond ok
            ]

        equal expect "reason" (Some StopReason.Cancelled) (failure result |> Option.map _.Reason)
        equal expect "the sleep began" [ ms 100.0 ] host.Waits
        equal expect "no attempt after the cut-short sleep" 1 transport.Requests.Length

    case "rule 2: a sleep cut short stops the loop on its own answer"
    <| fun expect ->
        let host, transport, result =
            sendScripted (fun host -> host.SleepCutShort <- true) call TimeSpan.Zero [ Respond unavailable; Respond ok ]

        equal expect "reason" (Some StopReason.Cancelled) (failure result |> Option.map _.Reason)
        equal expect "the sleep began" [ ms 100.0 ] host.Waits
        equal expect "no attempt after the cut-short sleep" 1 transport.Requests.Length

    case "rule 3: the loop keeps to the overall deadline"
    <| fun expect ->
        // Each attempt costs 400 ms on the virtual clock. After the first (400 ms elapsed) the 100 ms backoff ends at
        // 500 ms, inside the 1 s deadline; after the second (900 ms) the 200 ms backoff would end at 1100 ms.
        let deadlined = {
            call with
                Deadline = TimeSpan.FromSeconds 1.0
        }

        let host, transport, result =
            sendScripted ignore deadlined (ms 400.0) [ Respond unavailable; Respond unavailable; Respond ok ]

        equal expect "reason" (Some StopReason.DeadlineReached) (failure result |> Option.map _.Reason)
        equal expect "waits" [ ms 100.0 ] host.Waits
        equal expect "attempts" 2 transport.Requests.Length
        expect "the clock stayed inside the deadline" (host.Now <= TimeSpan.FromSeconds 1.0)

    case "rule 3: a retry-after that would pass the deadline stops the loop rather than being waited out"
    <| fun expect ->
        let deadlined = {
            call with
                Deadline = TimeSpan.FromSeconds 5.0
        }

        let throttled = response 503 [ "Retry-After", "60" ] ""

        let host, _, result =
            sendScripted ignore deadlined TimeSpan.Zero [ Respond throttled; Respond ok ]

        equal expect "reason" (Some StopReason.DeadlineReached) (failure result |> Option.map _.Reason)
        equal expect "no wait" [] host.Waits

    case "rule 4: the loop never retries once a streaming response has delivered a chunk"
    <| fun expect ->
        let host = VirtualHost(JitterDraw = 1.0)

        let transport =
            ScriptedTransport(host, [ CutOff([ "data: a\n\n" ], "reset"); Respond ok ], TimeSpan.Zero)

        let chunks = ResizeArray<string>()
        let result = runNow (HttpCall.stream host.Host policy transport call chunks.Add)

        equal
            expect
            "failure"
            (Some {
                Reason = StopReason.ChunkDelivered
                Attempts = 1
                LastError = Some(TransportError.Network "reset")
            })
            (failure result)

        equal expect "the chunk reached the caller once" [ "data: a\n\n" ] (List.ofSeq chunks)
        equal expect "one attempt" 1 transport.Requests.Length
        equal expect "no wait" [] host.Waits

    case "a streaming response that failed before any chunk is retried"
    <| fun expect ->
        let host = VirtualHost(JitterDraw = 1.0)
        let body = "data: one\n\ndata: two\n\n"

        let transport =
            ScriptedTransport(host, [ Fail "refused"; Respond(response 200 [] body) ], TimeSpan.Zero)

        let events = ResizeArray<ServerEvent>()
        let result = runNow (HttpCall.events host.Host policy transport call events.Add)
        equal expect "answered" (Ok(response 200 [] "")) result
        equal expect "events" [ "one"; "two" ] [ for e in events -> e.Data ]
        equal expect "attempts" 2 transport.Requests.Length

    case "rule 5: the loop reuses the call's idempotency key on every attempt"
    <| fun expect ->
        let keyed = {
            call with
                IdempotencyKey = Some "key-41"
        }

        let _, transport, result =
            sendScripted ignore keyed TimeSpan.Zero [ Respond unavailable; Fail "reset"; Respond ok ]

        equal expect "result" (Ok ok) result
        equal expect "attempts" 3 transport.Requests.Length

        for request in transport.Requests do
            equal expect "key" (Some "key-41") (Headers.tryFind HttpCall.IdempotencyKeyHeader request.Headers)

            equal expect "the rest of the request" call.Request {
                request with
                    Headers = call.Request.Headers
            }

    case "a call with no idempotency key sends its request as it is"
    <| fun expect ->
        let _, transport, _ = sendScripted ignore call TimeSpan.Zero [ Respond ok ]
        equal expect "request" [ call.Request ] transport.Requests

    case "the system host answers a cancelled sleep at once, and reads its clock and jitter source"
    <| fun expect ->
        let source = new System.Threading.CancellationTokenSource()
        let host = RetryHost.system source.Token
        let first = host.Clock()
        let second = host.Clock()
        expect "the clock runs forward" (first >= TimeSpan.Zero && second >= first)

        for _ in 1..20 do
            let draw = host.Jitter()
            expect (sprintf "draw %f" draw) (draw >= 0.0 && draw < 1.0)

        expect "not cancelled" (not (host.IsCancelled()))
        source.Cancel()
        expect "cancelled" (host.IsCancelled())
        equal expect "a sleep after cancellation" false (runNow (host.Sleep(TimeSpan.FromHours 1.0)))
]
