// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Transport

open System

/// How many times a call is attempted and how long it waits between attempts: retry as data.
type RetryPolicy = {
    /// Attempts in all, the first included. 1 is "no retries".
    MaxAttempts: int
    /// The backoff after the first failed attempt; it doubles with each further failure, up to `MaxBackoff`.
    InitialBackoff: TimeSpan
    /// The cap on the doubling backoff. It does not cap the server's retry-after, which the call's deadline bounds.
    MaxBackoff: TimeSpan
    /// The least wait after a 429 that carried no retry-after, scaled by the attempts made: a per-minute bucket is not
    /// refilled by a sub-second pause. `None` treats such a 429 like any transient failure.
    RateLimitFloor: TimeSpan option
}

/// Policies, and the policy check.
module RetryPolicy =

    /// Three attempts, 500 ms initial backoff, 30 s cap, no rate-limit floor.
    let defaults: RetryPolicy = {
        MaxAttempts = 3
        InitialBackoff = TimeSpan.FromMilliseconds 500.0
        MaxBackoff = TimeSpan.FromSeconds 30.0
        RateLimitFloor = None
    }

    /// One attempt, no retries.
    let noRetry: RetryPolicy = {
        MaxAttempts = 1
        InitialBackoff = TimeSpan.Zero
        MaxBackoff = TimeSpan.Zero
        RateLimitFloor = None
    }

    /// A policy as its author meant it: at least one attempt, no negative span, a cap no smaller than the initial
    /// backoff. `Error` names the first rule broken. The decision is total over any policy, so this is a check on the
    /// author's intent, not a precondition.
    let validate (policy: RetryPolicy) : Result<RetryPolicy, string> =
        if policy.MaxAttempts < 1 then
            Error $"MaxAttempts must be at least 1 (got {policy.MaxAttempts})"
        elif policy.InitialBackoff < TimeSpan.Zero then
            Error "InitialBackoff must not be negative"
        elif policy.MaxBackoff < policy.InitialBackoff then
            Error "MaxBackoff must be at least InitialBackoff"
        elif policy.RateLimitFloor |> Option.exists (fun floor -> floor < TimeSpan.Zero) then
            Error "RateLimitFloor must not be negative"
        else
            Ok policy

/// Why the retry loop stopped short of a success.
[<RequireQualifiedAccess>]
type StopReason =
    /// The caller cancelled.
    | Cancelled
    /// A streaming response had delivered a chunk: the caller has acted on part of a body, so the call is not retried.
    | ChunkDelivered
    /// The failure is not retry-worthy (`TransportError.isRetryable`).
    | NotRetryable
    /// The policy's attempts are spent.
    | AttemptsExhausted
    /// The next wait would pass the call's overall deadline.
    | DeadlineReached

/// What the retry loop does after a failed attempt.
[<RequireQualifiedAccess>]
type RetryDecision =
    /// Wait this long, then attempt again.
    | Wait of TimeSpan
    /// Do not attempt again.
    | Stop of StopReason

/// Everything the decision reads, each an argument: nothing is read from a clock, a random source or the world.
type RetryInput = {
    /// Attempts made so far, the failed one included: 1 after the first attempt.
    Attempt: int
    /// The failed attempt's error.
    Error: TransportError
    /// Time since the call began, read when the attempt failed.
    Elapsed: TimeSpan
    /// The call's overall budget, measured from its start.
    Deadline: TimeSpan
    /// A draw in [0, 1] from the caller's jitter source. Outside that range it is clamped; NaN reads as 0.
    Jitter: float
    /// Whether the caller has cancelled.
    Cancelled: bool
    /// Whether a streaming response delivered a chunk.
    ChunkDelivered: bool
}

/// The retry decision: pure, total and small. The attempt and the error in; wait this long, or stop, out.
///
/// Spans are read at whole-millisecond precision, truncated toward zero, and a negative span reads as zero. The stops
/// are tried in a fixed order, and the first that holds is the answer: cancelled, a chunk delivered, a failure that is
/// not retry-worthy, the attempts spent. Otherwise the wait is the largest of three: the backoff for this attempt with
/// its jitter, the server's retry-after, and the rate-limit floor; and when the wait would end past the deadline, the
/// decision stops instead.
module RetryDecision =

    /// The longest span the decision reads, in whole milliseconds: the whole milliseconds in `TimeSpan.MaxValue`,
    /// spelled out because Fable's `TimeSpan` has no `MaxValue`. A longer span reads as this one.
    [<Literal>]
    let MaxMilliseconds = 922_337_203_685_477L

    /// A span of `ms` whole milliseconds, exactly, for `ms` in [0, MaxMilliseconds]. On .NET the span is built from
    /// its tick count: a double holds neither every millisecond count this long nor its ticks.
    let private ofMs (ms: int64) : TimeSpan =
#if FABLE_COMPILER
        TimeSpan.FromMilliseconds(float ms)
#else
        TimeSpan.FromTicks(ms * TimeSpan.TicksPerMillisecond)
#endif

    /// The longest span the decision reads; the deadline of a call that has none.
    let longest: TimeSpan = ofMs MaxMilliseconds

    /// A span in whole milliseconds, truncated toward zero; a negative span reads as zero, and a span past `longest`
    /// as `longest`. Exact at every span: on .NET it divides the tick count. Under Fable a span is a double of
    /// milliseconds, which is compared before it is converted, so a span past the 64-bit range, an infinite one and
    /// one that is not a number are read (as `longest`, `longest` and zero) rather than wrapped or raised on.
    let toMs (span: TimeSpan) : int64 =
#if FABLE_COMPILER
        let ms = span.TotalMilliseconds

        if ms >= float MaxMilliseconds then MaxMilliseconds
        elif ms >= 1.0 then int64 ms
        else 0L
#else
        if span <= TimeSpan.Zero then
            0L
        else
            min MaxMilliseconds (span.Ticks / TimeSpan.TicksPerMillisecond)
#endif

    /// The backoff after `attempt` failed attempts, before jitter: `InitialBackoff` doubled `attempt - 1` times, capped
    /// at `MaxBackoff`. An attempt below 1 reads as 1.
    let backoffMs (policy: RetryPolicy) (attempt: int) : int64 =
        let cap = toMs policy.MaxBackoff

        let rec grow (acc: int64) (remaining: int) =
            if acc = 0L || acc >= cap || remaining <= 1 then
                min acc cap
            else
                grow (acc * 2L) (remaining - 1)

        grow (toMs policy.InitialBackoff) attempt

    /// The backoff with its jitter, in [backoff / 2, backoff]: the lower half is fixed, so a retry never fires at once
    /// on a non-zero backoff, and the upper half scales with the draw.
    let jitteredMs (backoff: int64) (jitter: float) : int64 =
        let draw =
            if Double.IsNaN jitter || jitter < 0.0 then 0.0
            elif jitter > 1.0 then 1.0
            else jitter

        let half = backoff / 2L
        half + int64 (Math.Floor(float (backoff - half) * draw))

    /// The rate-limit floor for this failure: `RateLimitFloor` times the attempts made, for a 429 that carried no
    /// retry-after; zero otherwise.
    let rateLimitFloorMs (policy: RetryPolicy) (attempt: int) (error: TransportError) : int64 =
        match error, policy.RateLimitFloor with
        | TransportError.Transient(response, None), Some floor when response.StatusCode = 429 ->
            let floor = toMs floor
            let attempt = int64 (max 1 attempt)

            if floor > 0L && attempt > MaxMilliseconds / floor then
                MaxMilliseconds
            else
                floor * attempt
        | _ -> 0L

    /// The wait before the next attempt, in milliseconds: the largest of the jittered backoff, the server's
    /// retry-after and the rate-limit floor.
    let waitMs (policy: RetryPolicy) (input: RetryInput) : int64 =
        let backoff = jitteredMs (backoffMs policy input.Attempt) input.Jitter

        let server =
            TransportError.retryAfter input.Error
            |> Option.map toMs
            |> Option.defaultValue 0L

        max backoff (max server (rateLimitFloorMs policy input.Attempt input.Error))

    /// The decision.
    let decide (policy: RetryPolicy) (input: RetryInput) : RetryDecision =
        if input.Cancelled then
            RetryDecision.Stop StopReason.Cancelled
        elif input.ChunkDelivered then
            RetryDecision.Stop StopReason.ChunkDelivered
        elif not (TransportError.isRetryable input.Error) then
            RetryDecision.Stop StopReason.NotRetryable
        elif input.Attempt >= policy.MaxAttempts then
            RetryDecision.Stop StopReason.AttemptsExhausted
        else
            let wait = waitMs policy input

            if toMs input.Elapsed + wait > toMs input.Deadline then
                RetryDecision.Stop StopReason.DeadlineReached
            else
                RetryDecision.Wait(ofMs wait)
