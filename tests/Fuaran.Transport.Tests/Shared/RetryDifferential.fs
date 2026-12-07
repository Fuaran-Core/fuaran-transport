// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The family `Proofs.Oracle`: the proved model of the retry decision and the error classifier
/// (`proofs/RetryModel.fst`, extracted to `proofs/oracle/RetryModel.fs`) run beside the functions that ship, over
/// generated inputs, and required to answer alike. The theorems are about the model; this file is what says the model
/// is about the code.
///
/// Three things are held here, each with a case that goes red when the thing is absent:
///
///   * the DIFFERENTIAL: the shipped function and the extracted model give the same answer on every generated input;
///   * the LAWS: what each theorem states, read off the shipped function's answers with this file's own integer
///     arithmetic and without the model, so a model that had drifted with the code would not hide a broken law;
///   * the GO-RED cases: a decision or a classifier with one rule broken, written here, which the differential and the
///     law must both refuse. A differential that cannot tell a broken decision from the shipped one proves nothing.
///
/// How a host's values reach the model. A span is its tick count (100 ns). On .NET every signed 64-bit tick count is
/// generated; under Fable a span is a double of milliseconds, so the generated counts are snapped to quarter
/// milliseconds, which that double holds exactly across the whole range. The jitter reaches the model as the SHARE of
/// the backoff's upper half the draw stands for: for a dyadic draw the share is this file's integer arithmetic, and for
/// any other draw (NaN, an infinity, a value outside [0, 1]) it is read from `RetryDecision.jitteredMs`, which a
/// separate case holds to its range.
module Fuaran.Transport.Tests.RetryDifferential

open System
open Fuaran.Transport
open Fuaran.Transport.Tests.Check
open Fuaran.Transport.Tests.Virtual

module M = RetryModel

// ── the generator: the same sequence on both hosts ───────────────────────────────────────────────────────────────

/// A 32-bit linear congruential step over `int` arithmetic, which wraps alike on .NET and under Fable, so a case
/// names its seed and a failure reproduces on either host.
type private Rand(seed: int) =
    let mutable state = seed

    /// The next value in `[0, bound)`.
    member _.Next(bound: int) : int =
        state <- state * 1664525 + 1013904223
        let positive = (state >>> 1) &&& 0x3FFFFFFF
        (positive ^^^ (positive >>> 15)) % bound

    /// True with probability `numerator / denominator`.
    member this.Chance(numerator: int, denominator: int) : bool = this.Next denominator < numerator

    /// A non-negative value of 62 random bits.
    member this.Bits62() : int64 =
        (int64 (this.Next 0x40000000) <<< 32)
        ||| (int64 (this.Next 0x40000000) <<< 2)
        ||| int64 (this.Next 4)

let private pick (r: Rand) (items: 'T list) : 'T =
    List.item (r.Next(List.length items)) items

// ── spans, and the tick count each was built from ────────────────────────────────────────────────────────────────

/// A span and the tick count this file built it from: the model is handed the count, the shipped function the span.
type private Spanned = { Span: TimeSpan; Ticks: bigint }

let private spanOf (ticks: int64) : Spanned =
#if FABLE_COMPILER
    let quarters = ticks / 2500L

    {
        Span = TimeSpan.FromMilliseconds(float quarters / 4.0)
        Ticks = bigint quarters * 2500I
    }
#else
    {
        Span = TimeSpan.FromTicks ticks
        Ticks = bigint ticks
    }
#endif

/// The tick count of a span a shipped function answered.
let private ticksOf (span: TimeSpan) : bigint =
#if FABLE_COMPILER
    bigint (int64 (span.TotalMilliseconds * 4.0)) * 2500I
#else
    bigint span.Ticks
#endif

let private ofMs (ms: int64) : Spanned = spanOf (ms * 10_000L)

/// The longest span the decision reads, as the library names it.
let private longest: Spanned = {
    Span = RetryDecision.longest
    Ticks = ticksOf RetryDecision.longest
}

/// `MaxMilliseconds`, written out: this file's arithmetic does not borrow the library's constant.
let private maxMs = 922337203685477I

/// A tick count in whole milliseconds as the decision's contract reads it: truncated toward zero, a negative count as
/// zero, a count past the longest span as the longest span. This file's own statement of it.
let private msOfTicks (ticks: bigint) : bigint =
    if ticks <= 0I then 0I else min maxMs (ticks / 10000I)

/// Tick counts, weighted toward the places a reading can go wrong: zero, negatives, sub-millisecond remainders, and
/// the top of the range.
let private genTicks (r: Rand) : int64 =
    match r.Next 10 with
    | 0 -> 0L
    | 1 -> -(r.Bits62() % 100_000_000L)
    | 2 -> -(r.Bits62())
    | 3
    | 4 -> int64 (r.Next 600_000) * 10_000L + int64 (r.Next 4) * 2500L
    | 5 -> r.Bits62() % 36_000_000_000L
    | 6 -> r.Bits62() % 10_000_000_000_000_000L
    | 7 -> r.Bits62()
    | 8 -> r.Bits62() + r.Bits62()
    | _ -> Int64.MaxValue - (r.Bits62() % 1_000_000_000_000L)

/// A span of up to four seconds, at quarter-millisecond steps.
let private genSmall (r: Rand) : Spanned =
    spanOf (int64 (r.Next 4000) * 10_000L + int64 (r.Next 4) * 2500L)

// ── the jitter ───────────────────────────────────────────────────────────────────────────────────────────────────

/// A jitter draw: a dyadic fraction this file can multiply exactly, or any double at all.
type private Draw =
    | Dyadic of numerator: int * log2: int
    | Raw of float

let private drawValue (draw: Draw) : float =
    match draw with
    | Dyadic(numerator, log2) -> float numerator / float (1 <<< log2)
    | Raw value -> value

let private genDraw (r: Rand) : Draw =
    match r.Next 6 with
    | 0 -> Dyadic(0, 0)
    | 1 -> Dyadic(1, 0)
    | 2
    | 3 ->
        let log2 = 1 + r.Next 10
        Dyadic(r.Next((1 <<< log2) + 1), log2)
    | 4 -> Raw(float (r.Next 1_000_000) / 1_000_000.0)
    | _ -> Raw(pick r [ nan; infinity; -infinity; -0.25; 1.5; 0.999999999999; 1e-300; -0.0 ])

/// 2^43: below it, the upper half times a dyadic numerator of at most 2^10 is exact in a double.
let private exactBelow = 8796093022208I

/// The share of the backoff's upper half the draw stands for, in whole milliseconds. For a dyadic draw over a
/// backoff a double multiplies exactly, it is integer arithmetic done here; otherwise it is what the shipped
/// `jitteredMs` added to the lower half.
let private share (backoff: bigint) (draw: Draw) : bigint =
    let upper = backoff - backoff / 2I

    match draw with
    | Dyadic(numerator, log2) when upper < exactBelow -> upper * bigint numerator / bigint (1 <<< log2)
    | _ ->
        let whole = int64 backoff
        bigint (RetryDecision.jitteredMs whole (drawValue draw) - whole / 2L)

// ── failures ─────────────────────────────────────────────────────────────────────────────────────────────────────

/// A failure as the library carries it and as the model does, with what this file knows of it by construction.
type private Failure = {
    Error: TransportError
    Model: M.error
    Retryable: bool
    RetryAfter: bigint option
    Bare429: bool
}

let private transientOf (status: int) (retryAfter: Spanned option) : Failure = {
    Error = TransportError.Transient(response status [] "busy", retryAfter |> Option.map (fun s -> s.Span))
    Model =
        M.Transient(
            bigint status,
            (match retryAfter with
             | Some s -> M.OSome s.Ticks
             | None -> M.ONone)
        )
    Retryable = true
    RetryAfter = retryAfter |> Option.map (fun s -> s.Ticks)
    Bare429 = (status = 429 && retryAfter.IsNone)
}

let private networkFailure: Failure = {
    Error = TransportError.Network "reset"
    Model = M.Network
    Retryable = true
    RetryAfter = None
    Bare429 = false
}

let private refusedFailure: Failure = {
    Error = TransportError.Refused "budget spent"
    Model = M.Refused
    Retryable = false
    RetryAfter = None
    Bare429 = false
}

let private permanentOf (status: int) : Failure = {
    Error = TransportError.Permanent(response status [] "no")
    Model = M.Permanent(bigint status)
    Retryable = false
    RetryAfter = None
    Bare429 = false
}

/// A failure as any classifier may answer it (`HttpCall.sendWith`): the default classifier's answers, and the answers
/// only a caller's own classifier gives, a status the default reads one way read the other.
let private genFailure (r: Rand) : Failure =
    let genRetryAfter () =
        match r.Next 4 with
        | 0
        | 1 -> None
        | 2 -> Some(genSmall r)
        | _ -> Some(spanOf (genTicks r))

    match r.Next 10 with
    | 0 -> networkFailure
    | 1 -> refusedFailure
    | 2 -> permanentOf (pick r [ 400; 401; 404; 418; 499 ])
    | 3 -> permanentOf (pick r [ 429; 500; 503; 599 ])
    | 4 -> transientOf (pick r [ 200; 302; 400; 404; 408; 425 ]) (genRetryAfter ())
    | _ -> transientOf (pick r [ 429; 429; 500; 503; 599 ]) (genRetryAfter ())

// ── the decision ─────────────────────────────────────────────────────────────────────────────────────────────────

/// One generated input, on both sides.
type private Scenario = {
    Policy: RetryPolicy
    Input: RetryInput
    ModelPolicy: M.policy
    ModelInput: M.input
    Failure: Failure
    Floor: bigint option
}

let private optOf (span: Spanned option) : M.opt<bigint> =
    match span with
    | Some s -> M.OSome s.Ticks
    | None -> M.ONone

let private genScenario (r: Rand) : Scenario =
    // One input in eight presses the rate-limit floor's product: a bare 429, a long floor, many attempts made.
    let stress = r.Chance(1, 8)

    let initial = if r.Chance(3, 4) then genSmall r else spanOf (genTicks r)

    let cap =
        match r.Next 4 with
        | 0
        | 1 -> spanOf (int64 (r.Next 120_000) * 10_000L)
        | 2 -> genSmall r
        | _ -> spanOf (genTicks r)

    let floor =
        if stress then
            Some(spanOf (abs (genTicks r)))
        else
            match r.Next 4 with
            | 0
            | 1 -> None
            | 2 -> Some(genSmall r)
            | _ -> Some(spanOf (genTicks r))

    let maxAttempts =
        if stress then
            Int32.MaxValue
        else
            pick r [ -1; 0; 1; 2; 3; 5; 8; 64; 5000; Int32.MaxValue ]

    let attempt =
        if stress then
            pick r [ 1; 2; 1000; 1_000_000; 2_000_000_000 ]
        else
            pick r [ -2; 0; 1; 1; 2; 2; 3; 4; 7; 40; 63; 1000; Int32.MaxValue ]

    let failure = if stress then transientOf 429 None else genFailure r
    let elapsed = if r.Chance(1, 2) then genSmall r else spanOf (genTicks r)
    let cancelled = (not stress) && r.Chance(1, 12)
    let delivered = (not stress) && r.Chance(1, 12)
    let draw = genDraw r

    let modelPolicy: M.policy = {
        max_attempts = bigint maxAttempts
        initial_backoff = initial.Ticks
        max_backoff = cap.Ticks
        rate_limit_floor = optOf floor
    }

    let drawn = share (M.backoff_ms modelPolicy (bigint attempt)) draw

    let modelInput (deadline: bigint) : M.input = {
        attempt = bigint attempt
        failure = failure.Model
        elapsed = elapsed.Ticks
        deadline = deadline
        jitter = drawn
        cancelled = cancelled
        chunk_delivered = delivered
    }

    let deadline =
        match r.Next 4 with
        | 0 -> spanOf (genTicks r)
        | 1
        | 2 -> longest
        | _ ->
            // The boundary: the wait the model computes ends a millisecond before, on, or a millisecond after it.
            let edge =
                msOfTicks elapsed.Ticks
                + M.wait_ms modelPolicy (modelInput 0I)
                + bigint (r.Next 3 - 1)

            if edge >= 0I && edge <= maxMs then
                ofMs (int64 edge)
            else
                longest

    {
        Policy = {
            MaxAttempts = maxAttempts
            InitialBackoff = initial.Span
            MaxBackoff = cap.Span
            RateLimitFloor = floor |> Option.map (fun s -> s.Span)
        }
        Input = {
            Attempt = attempt
            Error = failure.Error
            Elapsed = elapsed.Span
            Deadline = deadline.Span
            Jitter = drawValue draw
            Cancelled = cancelled
            ChunkDelivered = delivered
        }
        ModelPolicy = modelPolicy
        ModelInput = modelInput deadline.Ticks
        Failure = failure
        Floor = floor |> Option.map (fun s -> s.Ticks)
    }

let private scenarios (seed: int) (count: int) : Scenario list =
    let r = Rand seed
    [ for _ in 1..count -> genScenario r ]

let private modelReason (reason: StopReason) : M.stop_reason =
    match reason with
    | StopReason.Cancelled -> M.Cancelled
    | StopReason.ChunkDelivered -> M.ChunkDelivered
    | StopReason.NotRetryable -> M.NotRetryable
    | StopReason.AttemptsExhausted -> M.AttemptsExhausted
    | StopReason.DeadlineReached -> M.DeadlineReached

let private modelDecision (decision: RetryDecision) : M.decision =
    match decision with
    | RetryDecision.Wait span -> M.Wait(ticksOf span)
    | RetryDecision.Stop reason -> M.Stop(modelReason reason)

type private Decide = RetryPolicy -> RetryInput -> RetryDecision

/// THE DIFFERENTIAL: every input on which `decide` and the extracted model answer differently.
let private differences (decide: Decide) (inputs: Scenario list) : string list =
    inputs
    |> List.indexed
    |> List.choose (fun (index, s) ->
        let shipped = modelDecision (decide s.Policy s.Input)
        let model = M.decide s.ModelPolicy s.ModelInput

        if shipped = model then
            None
        else
            Some(
                sprintf
                    "input %d: the decision under test answers %A, the model %A (%A, %A)"
                    index
                    shipped
                    model
                    s.Policy
                    s.Input
            ))

/// THE LAWS: every input on which `decide`'s answer breaks what a theorem states, read without the model.
let private lawBreaks (decide: Decide) (inputs: Scenario list) : string list =
    inputs
    |> List.indexed
    |> List.collect (fun (index, s) ->
        let decision = decide s.Policy s.Input
        let breaks = ResizeArray<string>()

        let hold (law: string) (holds: bool) =
            if not holds then
                breaks.Add(sprintf "input %d breaks %s: %A (%A, %A)" index law decision s.Policy s.Input)

        // `stop_order`: each stop exactly when it holds and no earlier one does.
        let earlier =
            if s.Input.Cancelled then
                Some StopReason.Cancelled
            elif s.Input.ChunkDelivered then
                Some StopReason.ChunkDelivered
            elif not s.Failure.Retryable then
                Some StopReason.NotRetryable
            elif s.Input.Attempt >= s.Policy.MaxAttempts then
                Some StopReason.AttemptsExhausted
            else
                None

        // `decide_reads_only_the_answer`: the decision is the one for any failure that agrees on the class, the
        // retry-after and whether it is a bare 429; here, the plainest such failure.
        let plainest =
            match s.Failure.Retryable, TransportError.retryAfter s.Input.Error with
            | false, _ -> TransportError.Refused "plain"
            | true, _ when s.Failure.Bare429 -> TransportError.Transient(response 429 [] "plain", None)
            | true, Some wait -> TransportError.Transient(response 503 [] "plain", Some wait)
            | true, None -> TransportError.Network "plain"

        hold "decide_reads_only_the_answer" (decide s.Policy { s.Input with Error = plainest } = decision)

        match earlier, decision with
        | Some reason, _ -> hold "stop_order" (decision = RetryDecision.Stop reason)
        | None, RetryDecision.Stop reason -> hold "stop_order" (reason = StopReason.DeadlineReached)
        | None, RetryDecision.Wait span ->
            let ticks = ticksOf span
            let wait = msOfTicks ticks
            // `span_round_trip`: a wait is a whole number of milliseconds within the longest span.
            hold "span_round_trip" (ticks >= 0I && ticks % 10000I = 0I && ticks <= maxMs * 10000I)
            // `wait_honours_server`: never shorter than the server's retry-after, in whole milliseconds.
            match s.Failure.RetryAfter with
            | Some retryAfter -> hold "wait_honours_server" (wait >= msOfTicks retryAfter)
            | None -> ()
            // `rate_limit_floor_saturates`: a bare 429 waits the floor times the attempts made, or the longest span.
            match s.Failure.Bare429, s.Floor with
            | true, Some floor ->
                let made = bigint (max 1 s.Input.Attempt)
                hold "rate_limit_floor_saturates" (wait >= min maxMs (msOfTicks floor * made))
            | _ -> ()
            // `wait_within_deadline`: the wait ends at or before the deadline.
            hold "wait_within_deadline" (msOfTicks s.ModelInput.elapsed + wait <= msOfTicks s.ModelInput.deadline)

        List.ofSeq breaks)

/// A decision that never reads the server's retry-after.
let private ignoringRetryAfter: Decide =
    fun policy input ->
        let error =
            match input.Error with
            | TransportError.Transient(reply, Some _) when reply.StatusCode <> 429 ->
                TransportError.Transient(reply, None)
            | other -> other

        RetryDecision.decide policy { input with Error = error }

/// A decision that never reads the deadline.
let private withoutDeadline: Decide =
    fun policy input ->
        RetryDecision.decide policy {
            input with
                Elapsed = TimeSpan.Zero
                Deadline = RetryDecision.longest
        }

/// A decision that tries "the attempts are spent" before "the failure is not retry-worthy".
let private attemptsFirst: Decide =
    fun policy input ->
        if
            input.Attempt >= policy.MaxAttempts
            && not input.Cancelled
            && not input.ChunkDelivered
        then
            RetryDecision.Stop StopReason.AttemptsExhausted
        else
            RetryDecision.decide policy input

/// A decision whose rate-limit floor is the bare product, with no guard: it wraps.
let private unguardedFloor: Decide =
    fun policy input ->
        let floorless = { policy with RateLimitFloor = None }

        match RetryDecision.decide floorless input, input.Error, policy.RateLimitFloor with
        | RetryDecision.Stop reason, _, _ when reason <> StopReason.DeadlineReached -> RetryDecision.Stop reason
        | _, TransportError.Transient(reply, None), Some floor when reply.StatusCode = 429 ->
            let product = RetryDecision.toMs floor * int64 (max 1 input.Attempt)
            let wait = max (RetryDecision.waitMs floorless input) product

            if RetryDecision.toMs input.Elapsed + wait > RetryDecision.toMs input.Deadline then
                RetryDecision.Stop StopReason.DeadlineReached
            else
                RetryDecision.Wait((ofMs wait).Span)
        | _ -> RetryDecision.decide policy input

/// A decision that re-reads the response's status in place of the classifier's answer, as the default would read it.
let private reclassifying: Decide =
    fun policy input ->
        let error =
            match input.Error with
            | TransportError.Permanent reply when reply.StatusCode = 429 || reply.StatusCode >= 500 ->
                TransportError.Transient(reply, None)
            | TransportError.Transient(reply, _) when reply.StatusCode <> 429 && reply.StatusCode < 500 ->
                TransportError.Permanent reply
            | other -> other

        RetryDecision.decide policy { input with Error = error }

let private seeds = [ 20261207; 777; 31 ]
let private perSeed = 4000

/// Every scenario of every seed, generated once.
let private corpus: Lazy<Scenario list> =
    lazy (seeds |> List.collect (fun seed -> scenarios seed perSeed))

let private report (expect: string -> bool -> unit) (findings: string list) : unit =
    for finding in List.truncate 3 findings do
        expect finding false

    if List.length findings > 3 then
        expect (sprintf "and %d more" (List.length findings - 3)) false

/// A go-red case: a decision with one rule broken must be refused by the differential and by the named law.
let private goesRed (theorem: string) (what: string) (broken: Decide) : Case =
    case (sprintf "go-red, %s: a decision %s is refused by the differential and by the law" theorem what)
    <| fun expect ->
        expect "the differential refuses it" (not (differences broken corpus.Value).IsEmpty)

        expect
            (sprintf "the law %s refuses it" theorem)
            (lawBreaks broken corpus.Value
             |> List.exists (fun (finding: string) -> finding.Contains theorem))

// ── the classifier ───────────────────────────────────────────────────────────────────────────────────────────────

/// One generated response: whether it carries the refusal marker, its status, and its retry-after value before
/// padding (`None` when the header is absent).
type private Reply = {
    Marker: bool
    Status: int
    Core: string option
    Response: HttpResponse
}

let private genReply (r: Rand) : Reply =
    let marker = r.Chance(1, 4)

    let status =
        pick r [
            -1
            0
            100
            301
            400
            404
            428
            429
            429
            430
            499
            500
            500
            501
            503
            599
            600
            Int32.MaxValue
        ]

    let core =
        match r.Next 10 with
        | 0 -> None
        | 1 -> Some ""
        | 2 ->
            Some(
                pick r [
                    "abc"
                    "12a"
                    "-5"
                    "1.5"
                    "+7"
                    "1 2"
                    "0x10"
                    "Wed, 21 Oct 2015 07:28:00 GMT"
                    "１２"
                ]
            )
        | _ -> Some(String.init (1 + r.Next 13) (fun _ -> string (r.Next 10)))

    let before = pick r [ ""; ""; " "; "\t"; "  " ]
    let after = pick r [ ""; ""; " "; "\t"; " \t" ]

    let headers = [
        if marker then
            TransportError.RefusedHeader, "1"
        match core with
        | Some value -> "Retry-After", before + value + after
        | None -> ()
        "X-Request-Id", "r-1"
    ]

    {
        Marker = marker
        Status = status
        Core = core
        Response = response status (if r.Chance(1, 2) then List.rev headers else headers) "the body"
    }

let private replies (seed: int) (count: int) : Reply list =
    let r = Rand seed
    [ for _ in 1..count -> genReply r ]

let private modelError (error: TransportError) : M.error =
    match error with
    | TransportError.Network _ -> M.Network
    | TransportError.Transient(reply, retryAfter) ->
        M.Transient(
            bigint reply.StatusCode,
            (match retryAfter with
             | Some span -> M.OSome(ticksOf span)
             | None -> M.ONone)
        )
    | TransportError.Permanent reply -> M.Permanent(bigint reply.StatusCode)
    | TransportError.Refused _ -> M.Refused

type private Classify = HttpResponse -> TransportError

/// THE DIFFERENTIAL for the classifier, its retry-after reader and the two readers over its answer.
let private classifyDifferences (classify: Classify) (inputs: Reply list) : string list =
    inputs
    |> List.indexed
    |> List.choose (fun (index, reply) ->
        let shipped = classify reply.Response

        let header =
            match reply.Core with
            | Some value -> M.OSome [ for c in value -> bigint (int c) ]
            | None -> M.ONone

        let model = M.classify reply.Marker (bigint reply.Status) header

        let same =
            modelError shipped = model
            && TransportError.isRetryable shipped = M.is_retryable model
            && (TransportError.retryAfter shipped |> Option.map ticksOf) = (match M.retry_after model with
                                                                            | M.OSome ticks -> Some ticks
                                                                            | M.ONone -> None)

        if same then
            None
        else
            Some(
                sprintf
                    "reply %d: the classifier under test answers %A, the model %A (%A)"
                    index
                    shipped
                    model
                    reply.Response
            ))

/// The seconds a retry-after value carries, by this file's arithmetic: one or more ASCII digits, saturating.
let private secondsOf (value: string) : bigint option =
    if value <> "" && value |> Seq.forall (fun c -> c >= '0' && c <= '9') then
        Some(min 999999999I (value |> Seq.fold (fun acc c -> acc * 10I + bigint (int c - int '0')) 0I))
    else
        None

/// THE LAWS for the classifier (`classify_partition`, `retry_classes`, `retry_after_reads_header`), read without the
/// model.
let private classifyLawBreaks (classify: Classify) (inputs: Reply list) : string list =
    inputs
    |> List.indexed
    |> List.choose (fun (index, reply) ->
        let transientStatus = reply.Status = 429 || reply.Status >= 500

        let holds =
            match classify reply.Response with
            | TransportError.Refused reason -> reply.Marker && reason = reply.Response.Body
            | TransportError.Transient(kept, retryAfter) ->
                not reply.Marker
                && transientStatus
                && kept = reply.Response
                && (retryAfter |> Option.map ticksOf) = (reply.Core
                                                         |> Option.bind secondsOf
                                                         |> Option.map (fun seconds -> seconds * 10000000I))
            | TransportError.Permanent kept -> not reply.Marker && not transientStatus && kept = reply.Response
            | TransportError.Network _ -> false

        if holds then
            None
        else
            Some(sprintf "reply %d breaks the partition: %A" index reply.Response))

let private replyCorpus: Lazy<Reply list> =
    lazy (seeds |> List.collect (fun seed -> replies seed perSeed))

/// A classifier that reads a 429 as permanent.
let private rateLimitIsPermanent: Classify =
    fun reply ->
        match TransportError.classify reply with
        | TransportError.Transient(kept, _) when kept.StatusCode = 429 -> TransportError.Permanent kept
        | other -> other

/// A classifier that tries the status before the refusal marker.
let private statusBeforeMarker: Classify =
    fun reply ->
        if reply.StatusCode = 429 || reply.StatusCode >= 500 then
            TransportError.Transient(reply, TransportError.tryRetryAfter reply.Headers)
        else
            TransportError.classify reply

/// A classifier that drops the server's retry-after.
let private droppingRetryAfter: Classify =
    fun reply ->
        match TransportError.classify reply with
        | TransportError.Transient(kept, Some _) -> TransportError.Transient(kept, None)
        | other -> other

// ── the run ──────────────────────────────────────────────────────────────────────────────────────────────────────

/// What one run of the loop did, read from the virtual host, and what the loop was observed to read.
type private Ran = {
    Attempts: bigint
    Waits: bigint list
    Ended: M.ending
    Observed: M.observation list
}

/// Run `RetryLoop.run` over scripted failures on `host`, each attempt costing `cost` of virtual time; once the
/// failures are spent, the next attempt succeeds.
let private runLoop
    (host: RetryHost)
    (clock: unit -> TimeSpan)
    (advance: TimeSpan -> unit)
    (waits: unit -> TimeSpan list)
    (policy: RetryPolicy)
    (modelPolicy: M.policy)
    (deadline: Spanned)
    (draw: Draw)
    (cost: Spanned)
    (failures: Failure list)
    : Ran =
    let remaining = ref failures
    let made = ref 0
    let observed = ResizeArray<M.observation>()

    let attempt (_: unit -> unit) : Async<Result<int, TransportError>> = async {
        advance cost.Span
        made.Value <- made.Value + 1

        match remaining.Value with
        | failure :: rest ->
            remaining.Value <- rest

            observed.Add {
                failed_with = failure.Model
                at_elapsed = ticksOf (clock ())
                drew = share (M.backoff_ms modelPolicy (bigint made.Value)) draw
                was_cancelled = false
                had_delivered = false
            }

            return Error failure.Error
        | [] -> return Ok made.Value
    }

    let attempts, ended =
        match runNow (RetryLoop.run host policy deadline.Span attempt) with
        | Ok attempts -> bigint attempts, M.Succeeded
        | Error failure -> bigint failure.Attempts, M.Stopped(modelReason failure.Reason)

    {
        Attempts = attempts
        Waits = waits () |> List.map (fun wait -> msOfTicks (ticksOf wait))
        Ended = ended
        Observed = List.ofSeq observed
    }

/// One generated run: a policy with short backoffs, a deadline, an attempt cost, a draw and a script of failures.
type private Script = {
    RunPolicy: RetryPolicy
    RunModelPolicy: M.policy
    RunDeadline: Spanned
    RunDraw: Draw
    Cost: Spanned
    Failures: Failure list
}

let private genScript (r: Rand) : Script =
    let quarterMs (bound: int) = spanOf (int64 (r.Next bound) * 2500L)
    let maxAttempts = pick r [ 0; 1; 2; 3; 4; 6 ]
    let initial = quarterMs 1200
    let cap = quarterMs 12000
    let floor = if r.Chance(1, 2) then Some(quarterMs 2000) else None
    let deadline = if r.Chance(1, 3) then longest else quarterMs 32000

    let failures = [
        for _ in 1 .. r.Next 7 ->
            match r.Next 12 with
            | 0 -> permanentOf 404
            | 1 -> refusedFailure
            | 2
            | 3 -> networkFailure
            | 4
            | 5 -> transientOf 429 None
            | 6
            | 7 -> transientOf 503 None
            | _ -> transientOf (pick r [ 429; 503 ]) (Some(quarterMs 8000))
    ]

    {
        RunPolicy = {
            MaxAttempts = maxAttempts
            InitialBackoff = initial.Span
            MaxBackoff = cap.Span
            RateLimitFloor = floor |> Option.map (fun s -> s.Span)
        }
        RunModelPolicy = {
            max_attempts = bigint maxAttempts
            initial_backoff = initial.Ticks
            max_backoff = cap.Ticks
            rate_limit_floor = optOf floor
        }
        RunDeadline = deadline
        RunDraw = genDraw r
        Cost = quarterMs 800
        Failures = failures
    }

let private scripts: Lazy<Script list> =
    lazy
        (let r = Rand 777
         [ for _ in 1..1500 -> genScript r ])

/// Run a script on the paced virtual host: its clock moves by each attempt's cost and by each sleep, in full.
let private runPaced (script: Script) : Ran =
    let host = VirtualHost(JitterDraw = drawValue script.RunDraw)

    runLoop
        host.Host
        (fun () -> host.Now)
        host.Advance
        (fun () -> host.Waits)
        script.RunPolicy
        script.RunModelPolicy
        script.RunDeadline
        script.RunDraw
        script.Cost
        script.Failures

/// Every script on which the loop and the model's `run` (under `modelPolicy`) differ in attempts, waits or ending.
let private runDifferences (modelPolicy: Script -> M.policy) (inputs: Script list) : string list =
    inputs
    |> List.indexed
    |> List.choose (fun (index, script) ->
        let ran = runPaced script
        let model = M.run (modelPolicy script) script.RunDeadline.Ticks 1I ran.Observed

        if
            model.attempts = ran.Attempts
            && model.waits = ran.Waits
            && model.ended = ran.Ended
        then
            None
        else
            Some(
                sprintf
                    "script %d: the loop made %A attempt(s), waited %A and ended %A; the model %A, %A and %A"
                    index
                    ran.Attempts
                    ran.Waits
                    ran.Ended
                    model.attempts
                    model.waits
                    model.ended
            ))

/// The sum bound `run_waits_within_deadline` states: the waits sum to at most the deadline less the elapsed time at
/// the first failure, in whole milliseconds.
let private withinDeadline (deadline: Spanned) (ran: Ran) : bool =
    match ran.Observed with
    | [] -> ran.Waits.IsEmpty
    | first :: _ ->
        List.sum ran.Waits
        <= max 0I (msOfTicks deadline.Ticks - msOfTicks first.at_elapsed)

/// A host that is NOT paced: its sleeper answers "slept in full" and leaves the clock where it was.
let private runUnpaced (script: Script) : Ran =
    let now = ref TimeSpan.Zero
    let waits = ResizeArray<TimeSpan>()

    let host: RetryHost = {
        Clock = fun () -> now.Value
        Sleep =
            fun span ->
                waits.Add span
                async.Return true
        Jitter = fun () -> drawValue script.RunDraw
        IsCancelled = fun () -> false
    }

    runLoop
        host
        (fun () -> now.Value)
        (fun span -> now.Value <- now.Value + span)
        (fun () -> List.ofSeq waits)
        script.RunPolicy
        script.RunModelPolicy
        script.RunDeadline
        script.RunDraw
        script.Cost
        script.Failures

// ── the cases ────────────────────────────────────────────────────────────────────────────────────────────────────

let private decideCases: Case list = [
    case "decide: the extracted model and RetryDecision.decide answer alike on every generated input"
    <| fun expect -> report expect (differences RetryDecision.decide corpus.Value)

    case "decide: the shipped decision keeps every proved law, read without the model"
    <| fun expect -> report expect (lawBreaks RetryDecision.decide corpus.Value)

    case "decide: the generated inputs reach every answer"
    <| fun expect ->
        let answers =
            corpus.Value |> List.map (fun s -> M.decide s.ModelPolicy s.ModelInput)

        for reason in
            [
                M.Cancelled
                M.ChunkDelivered
                M.NotRetryable
                M.AttemptsExhausted
                M.DeadlineReached
            ] do
            expect (sprintf "no input stops with %A" reason) (List.contains (M.Stop reason) answers)

        expect
            "no input waits"
            (answers
             |> List.exists (fun a ->
                 match a with
                 | M.Wait _ -> true
                 | M.Stop _ -> false))

        expect "no input waits the longest span" (List.contains (M.Wait(maxMs * 10000I)) answers)

    goesRed "wait_honours_server" "that ignores the server's retry-after" ignoringRetryAfter
    goesRed "wait_within_deadline" "that never reads the deadline" withoutDeadline
    goesRed "stop_order" "that tries the spent attempts before the failure's class" attemptsFirst
    goesRed "rate_limit_floor_saturates" "whose rate-limit floor is an unguarded product" unguardedFloor
    goesRed "decide_reads_only_the_answer" "that re-reads the status in place of the classifier's answer" reclassifying
]

let private classifyCases: Case list = [
    case "classify: the extracted model and TransportError.classify answer alike on every generated response"
    <| fun expect -> report expect (classifyDifferences TransportError.classify replyCorpus.Value)

    case "classify: the shipped classifier keeps the partition and reads the retry-after, read without the model"
    <| fun expect -> report expect (classifyLawBreaks TransportError.classify replyCorpus.Value)

    case "go-red, classify_partition: a classifier with one rule broken is refused by the differential and by the law"
    <| fun expect ->
        for what, broken in
            [
                "a 429 read as permanent", rateLimitIsPermanent
                "the status tried before the refusal marker", statusBeforeMarker
                "the retry-after dropped", droppingRetryAfter
            ] do
            expect
                (sprintf "the differential refuses %s" what)
                (not (classifyDifferences broken replyCorpus.Value).IsEmpty)

            expect (sprintf "the law refuses %s" what) (not (classifyLawBreaks broken replyCorpus.Value).IsEmpty)
]

let private jitterCases: Case list = [
    case "jitter: the share the shipped jitter adds is a whole number within the upper half, for every draw"
    <| fun expect ->
        let r = Rand 31

        let draws =
            [
                nan
                infinity
                -infinity
                -1.0
                -0.0
                0.0
                1e-300
                0.5
                0.999999999999
                1.0
                1.0000001
                7.0
            ]
            @ [ for _ in 1..40 -> float (r.Next 1_000_000) / 1_000_000.0 ]

        let backoffs =
            [ 0L; 1L; 2L; 3L; 999L; 1000L; 30_000L; 922337203685477L ]
            @ [ for _ in 1..40 -> r.Bits62() % 922337203685478L ]

        for backoff in backoffs do
            for draw in draws do
                let added = RetryDecision.jitteredMs backoff draw - backoff / 2L

                expect
                    (sprintf
                        "backoff %d, draw %A: the share %d is outside [0, %d]"
                        backoff
                        draw
                        added
                        (backoff - backoff / 2L))
                    (added >= 0L && added <= backoff - backoff / 2L)

    case "jitter: for a dyadic draw the shipped share is the exact product, floored"
    <| fun expect ->
        let r = Rand 777

        for _ in 1..2000 do
            let backoff = r.Bits62() % 8796093022208L
            let log2 = 1 + r.Next 10
            let numerator = r.Next((1 <<< log2) + 1)
            let upper = bigint backoff - bigint backoff / 2I

            equal
                expect
                (sprintf "backoff %d, draw %d/2^%d" backoff numerator log2)
                (upper * bigint numerator / bigint (1 <<< log2))
                (bigint (
                    RetryDecision.jitteredMs backoff (float numerator / float (1 <<< log2))
                    - backoff / 2L
                ))
]

let private runCases: Case list = [
    case "run: the extracted run and RetryLoop.run agree on the attempts, the waits and the ending of every script"
    <| fun expect -> report expect (runDifferences (fun script -> script.RunModelPolicy) scripts.Value)

    case "run: on the paced host every run is paced, bounded by its attempts and within its deadline"
    <| fun expect ->
        for index, script in List.indexed scripts.Value do
            let ran = runPaced script

            expect
                (sprintf "script %d is not paced" index)
                (M.paced script.RunModelPolicy script.RunDeadline.Ticks 1I ran.Observed)

            expect
                (sprintf
                    "script %d made %A attempt(s) under a policy of %d"
                    index
                    ran.Attempts
                    script.RunPolicy.MaxAttempts)
                (ran.Attempts >= 1I
                 && ran.Attempts <= bigint (max 1 script.RunPolicy.MaxAttempts)
                 && bigint (List.length ran.Waits) < ran.Attempts)

            expect
                (sprintf "script %d waited %A, past its deadline" index ran.Waits)
                (withinDeadline script.RunDeadline ran)

    case "run: the scripts reach a success after retries, every stop the loop can take, and a wait"
    <| fun expect ->
        let endings = scripts.Value |> List.map (fun script -> (runPaced script).Ended)

        for ending in
            [
                M.Succeeded
                M.Stopped M.NotRetryable
                M.Stopped M.AttemptsExhausted
                M.Stopped M.DeadlineReached
            ] do
            expect (sprintf "no script ends %A" ending) (List.contains ending endings)

        expect
            "no script succeeds after a wait"
            (scripts.Value
             |> List.exists (fun script ->
                 let ran = runPaced script
                 ran.Ended = M.Succeeded && not ran.Waits.IsEmpty))

    case "go-red, run_is_bounded: a model allowed one attempt more than the policy is refused by the differential"
    <| fun expect ->
        let oneMore (script: Script) : M.policy = {
            script.RunModelPolicy with
                max_attempts = script.RunModelPolicy.max_attempts + 1I
        }

        expect "the differential refuses it" (not (runDifferences oneMore scripts.Value).IsEmpty)

    case
        "go-red, run_waits_within_deadline: on a host that is not paced the waits outrun the deadline, and `paced` says so"
    <| fun expect ->
        let outruns =
            scripts.Value
            |> List.filter (fun script -> not (withinDeadline script.RunDeadline (runUnpaced script)))

        expect "no script outruns its deadline on the host that is not paced" (not outruns.IsEmpty)

        for script in outruns do
            expect
                "a run that outran its deadline was called paced"
                (not (M.paced script.RunModelPolicy script.RunDeadline.Ticks 1I (runUnpaced script).Observed))
]

/// A transient failure whose server asked for `retryAfter`, and the decision on it with nothing else in the way.
let private afterRetryAfter (retryAfter: TimeSpan) : RetryDecision =
    RetryDecision.decide
        {
            MaxAttempts = 3
            InitialBackoff = TimeSpan.Zero
            MaxBackoff = TimeSpan.Zero
            RateLimitFloor = None
        }
        {
            Attempt = 1
            Error = TransportError.Transient(response 503 [] "", Some retryAfter)
            Elapsed = TimeSpan.Zero
            Deadline = RetryDecision.longest
            Jitter = 0.0
            Cancelled = false
            ChunkDelivered = false
        }

let private readingCases: Case list = [
#if FABLE_COMPILER
    case "reading: a span past the longest reads as the longest, and no span raises"
    <| fun expect ->
        equal expect "1e19 ms" RetryDecision.MaxMilliseconds (RetryDecision.toMs (TimeSpan.FromMilliseconds 1e19))
        equal expect "1e300 ms" RetryDecision.MaxMilliseconds (RetryDecision.toMs (TimeSpan.FromMilliseconds 1e300))

        equal
            expect
            "an infinite span"
            RetryDecision.MaxMilliseconds
            (RetryDecision.toMs (TimeSpan.FromMilliseconds infinity))

        equal expect "a negative infinite span" 0L (RetryDecision.toMs (TimeSpan.FromMilliseconds -infinity))
        equal expect "a span that is not a number" 0L (RetryDecision.toMs (TimeSpan.FromMilliseconds nan))
        equal expect "half a millisecond" 0L (RetryDecision.toMs (TimeSpan.FromMilliseconds 0.5))

    case "reading: an infinite deadline is the longest deadline, not a raise"
    <| fun expect ->
        equal
            expect
            "the decision"
            (RetryDecision.Wait(TimeSpan.FromMilliseconds 2000.0))
            (RetryDecision.decide
                {
                    MaxAttempts = 3
                    InitialBackoff = TimeSpan.Zero
                    MaxBackoff = TimeSpan.Zero
                    RateLimitFloor = None
                }
                {
                    Attempt = 1
                    Error = TransportError.Transient(response 503 [] "", Some(TimeSpan.FromMilliseconds 2000.0))
                    Elapsed = TimeSpan.Zero
                    Deadline = TimeSpan.FromMilliseconds infinity
                    Jitter = 0.0
                    Cancelled = false
                    ChunkDelivered = false
                })
#else
    case "reading: a span reads as exactly its whole milliseconds, to the top of the range"
    <| fun expect ->
        for ticks in
            [
                1L
                9_999L
                10_000L
                9_223_372_036_044_789_637L
                9_223_372_036_854_769_999L
                9_223_372_036_854_770_000L
                Int64.MaxValue
            ] do
            equal
                expect
                (sprintf "%d ticks" ticks)
                (min RetryDecision.MaxMilliseconds (ticks / 10_000L))
                (RetryDecision.toMs (TimeSpan.FromTicks ticks))

    case "reading: the longest span is exactly MaxMilliseconds"
    <| fun expect ->
        equal expect "ticks" (RetryDecision.MaxMilliseconds * 10_000L) RetryDecision.longest.Ticks
        equal expect "read back" RetryDecision.MaxMilliseconds (RetryDecision.toMs RetryDecision.longest)

    case "reading: a wait is exactly the whole milliseconds decided, however long"
    <| fun expect ->
        for ms in
            [
                2_000L
                273_790_415_734_352L
                922_337_203_685_476L
                RetryDecision.MaxMilliseconds
            ] do
            equal
                expect
                (sprintf "a retry-after of %d ms" ms)
                (RetryDecision.Wait(TimeSpan.FromTicks(ms * 10_000L)))
                (afterRetryAfter (TimeSpan.FromTicks(ms * 10_000L)))
#endif
    case "reading: a wait reads back as itself"
    <| fun expect ->
        for ms in [ 0L; 1L; 2_000L; 86_400_000L; 9_007_199_254_740L ] do
            match afterRetryAfter (ofMs ms).Span with
            | RetryDecision.Wait span -> equal expect (sprintf "%d ms" ms) ms (RetryDecision.toMs span)
            | other -> expect (sprintf "%d ms: %A" ms other) false
]

let private fingerprintCases: Case list = [
    case "fingerprint: the extracted model answers its fixed corpus as recorded, on this host"
    <| fun expect -> equal expect "fingerprint" OracleFingerprint.expected (OracleFingerprint.fingerprint ())
]

/// The family `Proofs.Oracle`.
let cases: Case list =
    decideCases
    @ classifyCases
    @ jitterCases
    @ runCases
    @ readingCases
    @ fingerprintCases
