// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The retry decision, as the pure function it is: its stops, their order, the wait's three parts and its totality.
module Fuaran.Transport.Tests.DecisionTests

open System
open Fuaran.Transport
open Fuaran.Transport.Tests.Check
open Fuaran.Transport.Tests.Virtual

let private ms (n: float) = TimeSpan.FromMilliseconds n

let private policy: RetryPolicy = {
    MaxAttempts = 5
    InitialBackoff = ms 100.0
    MaxBackoff = ms 1000.0
    RateLimitFloor = None
}

let private transient = TransportError.Transient(response 503 [] "", None)

let private input: RetryInput = {
    Attempt = 1
    Error = transient
    Elapsed = TimeSpan.Zero
    Deadline = RetryDecision.longest
    Jitter = 1.0
    Cancelled = false
    ChunkDelivered = false
}

let private draws = [ 0.0; 0.25; 0.5; 0.999; 1.0; -3.0; 7.0; nan; infinity; -infinity ]

let cases: Case list = [
    case "a retryable failure with attempts left waits the full backoff at the top draw"
    <| fun expect -> equal expect "decision" (RetryDecision.Wait(ms 100.0)) (RetryDecision.decide policy input)

    case "the backoff doubles with each attempt and stops at the cap"
    <| fun expect ->
        equal expect "backoffs" [ 100L; 200L; 400L; 800L; 1000L; 1000L ] [
            for n in 1..6 -> RetryDecision.backoffMs policy n
        ]

        equal expect "attempt below one" 100L (RetryDecision.backoffMs policy 0)

        equal
            expect
            "zero initial"
            0L
            (RetryDecision.backoffMs
                {
                    policy with
                        InitialBackoff = TimeSpan.Zero
                }
                40)

    case "the jittered backoff lies in [backoff / 2, backoff] for every draw, NaN and out-of-range draws included"
    <| fun expect ->
        for draw in draws do
            let jittered = RetryDecision.jitteredMs 1000L draw
            expect (sprintf "draw %f gave %d" draw jittered) (jittered >= 500L && jittered <= 1000L)

        equal expect "bottom draw" 500L (RetryDecision.jitteredMs 1000L 0.0)
        equal expect "NaN reads as zero" 500L (RetryDecision.jitteredMs 1000L nan)

    case "the wait is never shorter than the server's retry-after, for any draw"
    <| fun expect ->
        let error =
            TransportError.Transient(response 503 [] "", Some(TimeSpan.FromSeconds 3.0))

        for draw in draws do
            match
                RetryDecision.decide policy {
                    input with
                        Error = error
                        Jitter = draw
                }
            with
            | RetryDecision.Wait wait -> equal expect (sprintf "draw %f" draw) (TimeSpan.FromSeconds 3.0) wait
            | other -> expect (sprintf "draw %f stopped: %A" draw other) false

    case "a 429 without a retry-after waits the rate-limit floor times the attempts"
    <| fun expect ->
        let floored = {
            policy with
                RateLimitFloor = Some(TimeSpan.FromSeconds 15.0)
        }

        let error = TransportError.Transient(response 429 [] "", None)

        equal
            expect
            "second attempt"
            (RetryDecision.Wait(TimeSpan.FromSeconds 30.0))
            (RetryDecision.decide floored {
                input with
                    Attempt = 2
                    Error = error
            })

        equal
            expect
            "a 503 has no floor"
            (RetryDecision.Wait(ms 200.0))
            (RetryDecision.decide floored { input with Attempt = 2 })

    case "each stop holds, and the first that holds is the answer"
    <| fun expect ->
        let stop reason = RetryDecision.Stop reason
        let permanent = TransportError.Permanent(response 400 [] "")

        equal
            expect
            "cancelled"
            (stop StopReason.Cancelled)
            (RetryDecision.decide policy { input with Cancelled = true })

        equal
            expect
            "chunk delivered"
            (stop StopReason.ChunkDelivered)
            (RetryDecision.decide policy { input with ChunkDelivered = true })

        equal
            expect
            "not retryable"
            (stop StopReason.NotRetryable)
            (RetryDecision.decide policy { input with Error = permanent })

        equal
            expect
            "refused"
            (stop StopReason.NotRetryable)
            (RetryDecision.decide policy {
                input with
                    Error = TransportError.Refused "q"
            })

        equal
            expect
            "attempts spent"
            (stop StopReason.AttemptsExhausted)
            (RetryDecision.decide policy { input with Attempt = 5 })

        equal
            expect
            "deadline"
            (stop StopReason.DeadlineReached)
            (RetryDecision.decide policy {
                input with
                    Elapsed = ms 950.0
                    Deadline = ms 1000.0
            })

        equal
            expect
            "cancelled before everything"
            (stop StopReason.Cancelled)
            (RetryDecision.decide policy {
                input with
                    Cancelled = true
                    ChunkDelivered = true
                    Error = permanent
                    Attempt = 99
                    Elapsed = RetryDecision.longest
                    Deadline = TimeSpan.Zero
            })

        equal
            expect
            "a delivered chunk before a permanent error"
            (stop StopReason.ChunkDelivered)
            (RetryDecision.decide policy {
                input with
                    ChunkDelivered = true
                    Error = permanent
            })

    case "a wait that ends exactly at the deadline is taken"
    <| fun expect ->
        equal
            expect
            "decision"
            (RetryDecision.Wait(ms 100.0))
            (RetryDecision.decide policy {
                input with
                    Elapsed = ms 900.0
                    Deadline = ms 1000.0
            })

    case "no retries under the no-retry policy"
    <| fun expect ->
        equal
            expect
            "decision"
            (RetryDecision.Stop StopReason.AttemptsExhausted)
            (RetryDecision.decide RetryPolicy.noRetry input)

    case "the decision is total: extreme and negative inputs answer without raising"
    <| fun expect ->
        let wild = {
            MaxAttempts = Int32.MaxValue
            InitialBackoff = RetryDecision.longest
            MaxBackoff = (TimeSpan.Zero - RetryDecision.longest)
            RateLimitFloor = Some RetryDecision.longest
        }

        let error429 = TransportError.Transient(response 429 [] "", None)

        for attempt in [ Int32.MinValue; -1; 0; 1; 2; 63; 64; Int32.MaxValue - 1 ] do
            for elapsed in
                [
                    (TimeSpan.Zero - RetryDecision.longest)
                    TimeSpan.Zero
                    RetryDecision.longest
                ] do
                for draw in draws do
                    for p in [ policy; wild ] do
                        let decision =
                            RetryDecision.decide p {
                                input with
                                    Attempt = attempt
                                    Error = error429
                                    Elapsed = elapsed
                                    Jitter = draw
                            }

                        match decision with
                        | RetryDecision.Wait wait -> expect (sprintf "negative wait %A" wait) (wait >= TimeSpan.Zero)
                        | RetryDecision.Stop _ -> ()

    case "the policy check names the first rule broken"
    <| fun expect ->
        equal expect "defaults" (Ok RetryPolicy.defaults) (RetryPolicy.validate RetryPolicy.defaults)
        expect "zero attempts" (Result.isError (RetryPolicy.validate { policy with MaxAttempts = 0 }))
        expect "negative backoff" (Result.isError (RetryPolicy.validate { policy with InitialBackoff = ms -1.0 }))
        expect "cap below backoff" (Result.isError (RetryPolicy.validate { policy with MaxBackoff = ms 50.0 }))

        expect
            "negative floor"
            (Result.isError (
                RetryPolicy.validate {
                    policy with
                        RateLimitFloor = Some(ms -1.0)
                }
            ))
]
