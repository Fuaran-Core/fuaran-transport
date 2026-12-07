// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The model's cross-host fingerprint: the extracted retry model driven over one fixed generated corpus, every
/// answer folded into one number. The .NET host and the Fable runner both compute it and hold it to `expected`, so
/// Fable's transpilation of the model is held to the .NET run of it. This file sits in the Fable oracle directory,
/// which the proof leg's independence guard holds to reaching the extracted modules and nothing else, so it names no
/// library module: its generator and its fold are written out.
module OracleFingerprint

/// The fingerprint the two hosts last agreed on. A model edit that changes any answer moves it, and the leg says so
/// on both hosts.
let expected: bigint = 138200090I

let private modulus: bigint = 1000000007I

let private fold (h: bigint) (code: bigint) : bigint =
    (((h * 31I + code) % modulus) + modulus) % modulus

/// A linear congruential source over bigint, the same on both hosts.
type private Source(seed: bigint) =
    let mutable state = seed

    /// The next value in `[0, bound)`, for a bound of at most 32768.
    member _.Next(bound: bigint) : bigint =
        state <- (state * 1103515245I + 12345I) % 2147483648I
        (state / 65536I) % bound

    /// A value of 60 random bits.
    member this.Wide() : bigint =
        let a = this.Next 32768I
        let b = this.Next 32768I
        let c = this.Next 32768I
        let d = this.Next 32768I
        a * 35184372088832I + b * 1073741824I + c * 32768I + d

/// A tick count: zero, a negative, a small span with a sub-millisecond remainder, a long one, the top of the range.
let private ticks (s: Source) : bigint =
    let kind = s.Next 8I
    let wide = s.Wide()

    if kind = 0I then
        0I
    elif kind = 1I then
        -(wide % 100000000I)
    elif kind <= 4I then
        (wide % 600000I) * 10000I + (wide % 4I) * 2500I
    elif kind = 5I then
        wide % 10000000000000000I
    elif kind = 6I then
        wide * 8I
    else
        RetryModel.int64_max - (wide % 1000000000000I)

let private failure (s: Source) : RetryModel.error =
    let kind = s.Next 8I
    let status = if s.Next 2I = 0I then 429I else 503I
    let retryAfter = ticks s
    let carries = s.Next 2I

    if kind = 0I then
        RetryModel.Network
    elif kind = 1I then
        RetryModel.Refused
    elif kind = 2I then
        RetryModel.Permanent 404I
    elif carries = 0I then
        RetryModel.Transient(status, RetryModel.ONone)
    else
        RetryModel.Transient(status, RetryModel.OSome retryAfter)

let private policy (s: Source) : RetryModel.policy =
    let maxAttempts = s.Next 9I
    let initial = ticks s
    let cap = ticks s
    let floor = ticks s
    let hasFloor = s.Next 2I

    {
        max_attempts = maxAttempts
        initial_backoff = initial
        max_backoff = cap
        rate_limit_floor =
            if hasFloor = 0I then
                RetryModel.ONone
            else
                RetryModel.OSome floor
    }

let private reasonCode (reason: RetryModel.stop_reason) : bigint =
    match reason with
    | RetryModel.Cancelled -> 1I
    | RetryModel.ChunkDelivered -> 2I
    | RetryModel.NotRetryable -> 3I
    | RetryModel.AttemptsExhausted -> 4I
    | RetryModel.DeadlineReached -> 5I

let private decisionCode (decision: RetryModel.decision) : bigint =
    match decision with
    | RetryModel.Wait span -> 7I + span % modulus
    | RetryModel.Stop reason -> reasonCode reason

let private errorCode (error: RetryModel.error) : bigint =
    match error with
    | RetryModel.Network -> 1I
    | RetryModel.Refused -> 2I
    | RetryModel.Permanent status -> 3I + status
    | RetryModel.Transient(status, RetryModel.ONone) -> 5I + status * 2I
    | RetryModel.Transient(status, RetryModel.OSome span) -> 7I + status * 3I + span % modulus

let private endingCode (ending: RetryModel.ending) : bigint =
    match ending with
    | RetryModel.Succeeded -> 11I
    | RetryModel.Stopped reason -> reasonCode reason

/// The fingerprint of the extracted model over the fixed corpus.
let fingerprint () : bigint =
    let s = Source 20261207I
    let mutable h = 7I

    // The decision and the wait it computes.
    for _ in 1..600 do
        let p = policy s
        let attempt = s.Next 12I
        let failed = failure s
        let elapsed = ticks s
        let bounded = s.Next 2I
        let deadline = ticks s
        let jitter = s.Wide() % 5000I - 100I
        let cancelled = s.Next 12I = 0I
        let delivered = s.Next 12I = 0I

        let input: RetryModel.input = {
            attempt = attempt
            failure = failed
            elapsed = elapsed
            deadline =
                if bounded = 0I then
                    deadline
                else
                    RetryModel.of_ms RetryModel.max_ms
            jitter = jitter
            cancelled = cancelled
            chunk_delivered = delivered
        }

        h <- fold h (decisionCode (RetryModel.decide p input))
        h <- fold h (RetryModel.wait_ms p input)

    // The classifier and its retry-after reader: one code unit in eleven is not a digit.
    for _ in 1..300 do
        let marker = s.Next 4I = 0I
        let status = if s.Next 3I = 0I then 429I else 400I + s.Next 200I
        let length = int (s.Next 14I)
        let units = [ for _ in 1..length -> 48I + s.Next 11I ]
        let absent = s.Next 5I = 0I

        let header = if absent then RetryModel.ONone else RetryModel.OSome units

        let classified = RetryModel.classify marker status header
        h <- fold h (errorCode classified)
        h <- fold h (if RetryModel.is_retryable classified then 1I else 0I)

    // The run and its pacing.
    for _ in 1..120 do
        let maxAttempts = s.Next 6I
        let initial = s.Next 1000I * 10000I
        let cap = s.Next 20000I * 10000I
        let hasFloor = s.Next 2I
        let floor = s.Next 2000I * 10000I
        let deadline = s.Wide() % 600000000I
        let count = int (s.Next 6I)

        let p: RetryModel.policy = {
            max_attempts = maxAttempts
            initial_backoff = initial
            max_backoff = cap
            rate_limit_floor =
                if hasFloor = 0I then
                    RetryModel.ONone
                else
                    RetryModel.OSome floor
        }

        let mutable at = 0I

        let observations: RetryModel.observation list = [
            for _ in 1..count ->
                at <- at + s.Wide() % 30000000I
                let failed = failure s
                let drew = s.Next 3000I

                {
                    failed_with = failed
                    at_elapsed = at
                    drew = drew
                    was_cancelled = false
                    had_delivered = false
                }
        ]

        let account = RetryModel.run p deadline 1I observations
        h <- fold h account.attempts

        for wait in account.waits do
            h <- fold h wait

        h <- fold h (endingCode account.ended)

        h <-
            fold
                h
                (if RetryModel.paced p deadline 1I observations then
                     1I
                 else
                     0I)

    h
