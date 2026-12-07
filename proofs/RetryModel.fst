(*
   Copyright 2026 Diametrical Ltd

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
*)

/// Phases 777 and 785 — the retry decision and the error classifier, modelled in F* and proved.
///
/// # What this module is
///
/// A model of `TransportError.classify`, `tryRetryAfter`, `isRetryable` and `retryAfter`
/// (`src/Fuaran.Transport/TransportError.fs`) and of `RetryDecision.toMs`, `backoffMs`, `jitteredMs`,
/// `rateLimitFloorMs`, `waitMs` and `decide` (`src/Fuaran.Transport/RetryDecision.fs`), clause for clause:
/// every definition names its F# counterpart in the comment above it. `run` is the sequence of decisions the
/// retry loop takes over the failures of one call (`RetryLoop.run`, without its interleaving with real time).
/// The differential host (`tests/Fuaran.Transport.Tests/Shared/RetryDifferential.fs`) runs the extraction of
/// this module beside the shipped functions over generated inputs and requires the same answer: that host
/// is the only thing that says this model is about the code that ships.
///
/// # What is modelled concretely, and the units
///
/// A span is its count of TICKS (100 ns), a signed 64-bit integer, which is what a .NET `TimeSpan` is. The
/// reading of a span in whole milliseconds (`to_ms`), the doubling backoff and its cap, the jitter's half
/// and half, the rate-limit floor with its guard, the three-way maximum, the five stops and their order, the
/// digits of a retry-after and their saturating fold are all definitions here, not parameters.
///
/// Every arithmetic operation of every extracted definition is one of six CHECKED operators (`add64`,
/// `sub64`, `mul64`, `div64`, `add32`, `sub32`), whose precondition is that the exact result is a signed
/// 64-bit (or 32-bit) integer. The module type-checks, so no operation the decision performs can leave the
/// range; `Proofs.Ladder` holds the extraction to performing arithmetic nowhere else.
///
/// # The parameters, and what is assumed of each
///
///   * **The jitter.** Production draws a double in [0, 1] and computes
///     `floor (float (backoff - half) * draw)` in floating point. The model takes the result, the draw's
///     SHARE of the backoff's upper half in whole milliseconds, as an integer, and reads a share below zero
///     as zero and one above the upper half as the upper half. Every theorem holds for every share. That the
///     floating-point expression answers an integer in that range is the assumed rung (the ladder's
///     `jitter-share-in-range`), which the differential exercises.
///   * **What the classifier is handed.** Whether the refusal marker is among the response's headers, the
///     status, and the retry-after header's value as its UTF-16 code units after trimming (`ONone` when the
///     header is absent). Finding a header by name and trimming its value are not modelled.
///   * **A run's observations.** What the loop reads after each failed attempt. The run theorems that
///     mention time are conditional on `paced`: the clock never goes backwards and each wait is slept in
///     full. They are named as conditional in the ladder.
///
/// # What differs from the earlier statement of this proof
///
/// An earlier statement of these theorems was written for a retry loop whose backoff was deterministic and
/// computed in floating point, which gave up when a retry-after exceeded the backoff cap, and whose total
/// wait was bounded by the attempts times that cap. The function proved here is a decision, not a loop: it
/// takes the jitter, the elapsed time, the deadline and the two stop flags as arguments, computes in whole
/// milliseconds, never caps the server's retry-after, and is bounded by the call's deadline instead.
///
/// # The theorems
///
///   * `classify_partition`, `retry_classes`, `classified_retryable` — the classifier answers `Refused`
///     exactly when the marker is present, else `Transient` exactly when the status is 429 or at least 500,
///     else `Permanent`, keeping the status and the retry-after; every error is in exactly one class, and it
///     is retry-worthy exactly when that class is `Network` or `Transient`.
///   * `retry_after_reads_header` — a retry-after that is one or more digits reads as exactly its decimal
///     value in seconds, or as `max_retry_after_seconds` when it is larger; anything else reads as absent.
///   * `backoff_closed_form`, `backoff_monotone` — the backoff is the initial backoff doubled once per
///     earlier attempt, capped; it never shrinks as attempts are made.
///   * `wait_bounds`, `wait_monotone_in_jitter` — the wait lies between the largest of half the backoff,
///     the server's retry-after and the floor, and the largest of the whole backoff and the same two, for
///     every jitter; both ends are attained, and a larger share never shortens the wait.
///   * `wait_honours_server`, `wait_honours_header` — a `Wait` is never shorter than the server's
///     retry-after read in whole milliseconds, never shorter than a retry-after that is a whole number of
///     milliseconds, and never shorter than the seconds a classified response's header carried.
///   * `rate_limit_floor_saturates` — the floor a bare 429 imposes is the policy's floor times the attempts
///     made, or `max_ms` when that product is larger; it is zero for every other failure.
///   * `wait_within_deadline` — a `Wait` ends at or before the deadline in the whole milliseconds the
///     decision reads both in, and as a span it is no longer than the deadline, or it is zero. (Zero is what
///     a deadline already behind the clock by less than a millisecond admits; the next decision stops.)
///   * `stop_order` — each stop is answered exactly when it holds and no earlier one does, in the fixed
///     order; a `Wait` exactly when none holds, and then it is the wait `wait_ms` computes.
///   * `span_round_trip` — the wait, as a span, is a signed 64-bit tick count and reads back as itself.
///   * `run_is_bounded` — a run makes at most `max_attempts` attempts (and at least the one it starts
///     with) and takes at most one wait fewer, whatever the failures are.
///   * `run_waits_within_deadline` — over a paced run the waits sum to at most the deadline less the
///     elapsed time at the first failure. `every_wait_within_deadline` is the unconditional half.
///   * `decide_reads_only_the_answer` — the decision reads a failure through its retry class, its
///     retry-after and whether it is a 429 with none, and through nothing else.
///
/// # Which theorems are about the default classifier, and which hold for any
///
/// A call reads each non-success response through a classifier the caller may supply (`HttpCall.sendWith`),
/// with `TransportError.classify` as the default. The decision and a run are stated over the classifier's
/// ANSWER, an `error`, and every theorem about them quantifies over every `error`: `stop_order`,
/// `wait_bounds`, `wait_honours_server`, `wait_within_deadline`, `rate_limit_floor_saturates`,
/// `run_is_bounded` and `run_waits_within_deadline` hold whatever classifier produced the failure, and
/// `decide_reads_only_the_answer` says which three parts of its answer steer the decision. The theorems that
/// name `classify` (`classify_partition`, `classified_retryable`, `retry_after_reads_header`,
/// `wait_honours_header`) are about the default classifier.
///
/// Nothing is admitted or assumed.
module RetryModel

#set-options "--fuel 0 --ifuel 0"

(* ───────────────────────────────────────────────────────────────────
   Small closed types the model owns, so the extraction references
   `Prims` and nothing else.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `'a option`.
type opt (a: Type0) =
  | ONone : opt a
  | OSome : item: a -> opt a

(* ───────────────────────────────────────────────────────────────────
   Machine integers, and the six checked operators. Every arithmetic
   operation below this section is one of them.
   ─────────────────────────────────────────────────────────────────── *)

let int64_min : int = -9223372036854775808
let int64_max : int = 9223372036854775807
let int32_min : int = -2147483648
let int32_max : int = 2147483647

/// F#: `int64`.
type i64 = x: int{int64_min <= x /\ x <= int64_max}

/// F#: `int` (and a `char`'s code unit).
type i32 = x: int{int32_min <= x /\ x <= int32_max}

/// F#: `+` on `int64`. The exact sum is a signed 64-bit integer.
let add64 (a: i64) (b: i64)
  : Pure i64 (requires int64_min <= a + b /\ a + b <= int64_max) (ensures fun r -> r == a + b) =
  a + b

/// F#: `-` on `int64`.
let sub64 (a: i64) (b: i64)
  : Pure i64 (requires int64_min <= a - b /\ a - b <= int64_max) (ensures fun r -> r == a - b) =
  a - b

/// F#: `*` on `int64`.
let mul64 (a: i64) (b: i64)
  : Pure i64 (requires int64_min <= op_Star a b /\ op_Star a b <= int64_max)
             (ensures fun r -> r == op_Star a b) =
  op_Star a b

/// F#: `/` on `int64`, where the dividend is not negative and the divisor is positive: there the
/// truncating division of the two hosts and the flooring division of this model agree.
let div64 (a: i64) (b: i64) : Pure i64 (requires a >= 0 /\ b > 0) (ensures fun r -> r == a / b) =
  a / b

/// F#: `+` on `int`.
let add32 (a: i32) (b: i32)
  : Pure i32 (requires int32_min <= a + b /\ a + b <= int32_max) (ensures fun r -> r == a + b) =
  a + b

/// F#: `-` on `int`.
let sub32 (a: i32) (b: i32)
  : Pure i32 (requires int32_min <= a - b /\ a - b <= int32_max) (ensures fun r -> r == a - b) =
  a - b

(* ───────────────────────────────────────────────────────────────────
   Spans — `RetryDecision.MaxMilliseconds`, `toMs`, `ofMs`.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `TimeSpan.TicksPerMillisecond`.
let ticks_per_ms : int = 10000

/// F#: `RetryDecision.MaxMilliseconds`, the whole milliseconds in the longest span.
let max_ms : int = 922337203685477

/// A span as the decision reads it: whole milliseconds, from zero to `max_ms`.
type ms = x: int{0 <= x /\ x <= max_ms}

/// F#: `RetryDecision.toMs` — a span in whole milliseconds, truncated toward zero; a negative span reads
/// as zero, and a longer one than `max_ms` as `max_ms`.
let to_ms (span: i64) : ms =
  if span <= 0 then 0
  else
    let whole = div64 span ticks_per_ms in
    if max_ms < whole then max_ms else whole

/// F#: `RetryDecision.ofMs` — whole milliseconds as a span.
let of_ms (w: ms) : i64 = mul64 w ticks_per_ms

(* ───────────────────────────────────────────────────────────────────
   Errors and the classifier — `TransportError.fs`.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `TransportError`. A `Transient` keeps the response's status and the server's retry-after, a
/// `Permanent` the status; the message, the body and the other headers are read by no decision.
type error =
  | Network : error
  | Transient : status: i32 -> retry_after_span: opt i64 -> error
  | Permanent : status: i32 -> error
  | Refused : error

/// F#: `TransportError.MaxRetryAfterSeconds`.
let max_retry_after_seconds : int = 999999999

/// F#: `TimeSpan.TicksPerSecond`.
let ticks_per_second : int = 10000000

/// A retry-after in whole seconds, as the fold holds it.
type seconds = x: int{0 <= x /\ x <= max_retry_after_seconds}

/// F#: `c >= '0' && c <= '9'`, over the character's code unit.
let is_digit (c: i32) : bool = 48 <= c && c <= 57

#push-options "--fuel 1 --ifuel 1"

/// F#: `Seq.forall (fun c -> c >= '0' && c <= '9')`.
let rec all_digits (cs: list i32) : Tot bool (decreases cs) =
  match cs with
  | [] -> true
  | c :: rest -> is_digit c && all_digits rest

/// F#: the fold of `tryRetryAfter` — each digit shifts the seconds one decimal place, and the result
/// saturates at `max_retry_after_seconds` at every step, so it never leaves the 64-bit range.
let rec seconds_fold (acc: seconds) (cs: list i32)
  : Pure seconds (requires all_digits cs) (ensures fun _ -> True) (decreases cs) =
  match cs with
  | [] -> acc
  | c :: rest ->
      let next = add64 (mul64 acc 10) (sub32 c 48) in
      seconds_fold (if max_retry_after_seconds < next then max_retry_after_seconds else next) rest

/// F#: `TransportError.tryRetryAfter`, from the header's trimmed value: one or more ASCII digits are a
/// whole number of seconds; an absent header, an empty value and any other character read as absent.
let try_retry_after (header: opt (list i32)) : opt i64 =
  match header with
  | ONone -> ONone
  | OSome cs ->
      (match cs with
       | [] -> ONone
       | _ :: _ -> if all_digits cs then OSome (mul64 (seconds_fold 0 cs) ticks_per_second) else ONone)

/// F#: `TransportError.classify` — the refusal marker first, then 429 or any status from 500 up as
/// `Transient` with the server's retry-after, and every other status `Permanent`.
let classify (marker: bool) (status: i32) (header: opt (list i32)) : error =
  if marker then Refused
  else if status = 429 || status >= 500 then Transient status (try_retry_after header)
  else Permanent status

/// F#: `TransportError.isRetryable`.
let is_retryable (e: error) : bool =
  match e with
  | Network -> true
  | Transient _ _ -> true
  | Permanent _ -> false
  | Refused -> false

/// F#: `TransportError.retryAfter`.
let retry_after (e: error) : opt i64 =
  match e with
  | Transient _ wait -> wait
  | Network -> ONone
  | Permanent _ -> ONone
  | Refused -> ONone

(* ───────────────────────────────────────────────────────────────────
   The policy and the decision — `RetryDecision.fs`.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `RetryPolicy`. Any policy: the decision is total over one `RetryPolicy.validate` refuses.
type policy = {
  max_attempts: i32;
  initial_backoff: i64;
  max_backoff: i64;
  rate_limit_floor: opt i64;
}

/// F#: `StopReason`.
type stop_reason =
  | Cancelled
  | ChunkDelivered
  | NotRetryable
  | AttemptsExhausted
  | DeadlineReached

/// F#: `RetryDecision`. A `Wait` carries its span.
type decision =
  | Wait : span: i64 -> decision
  | Stop : reason: stop_reason -> decision

/// F#: `RetryInput`. `jitter` is the draw's share of the backoff's upper half, in whole milliseconds
/// (the module header says what is assumed of it).
type input = {
  attempt: i32;
  failure: error;
  elapsed: i64;
  deadline: i64;
  jitter: i64;
  cancelled: bool;
  chunk_delivered: bool;
}

/// The backoff while it doubles: below twice the longest span, so doubling it stays in range.
type doubling = x: int{0 <= x /\ x < 2 * max_ms}

/// What is left of `grow`'s countdown, as a measure.
let countdown (remaining: i32) : nat = if remaining > 0 then remaining else 0

/// F#: `backoffMs`'s loop — double until the backoff is zero, reaches the cap, or the attempts are
/// counted down; answer the smaller of the backoff and the cap.
let rec grow (cap: ms) (acc: doubling) (remaining: i32)
  : Tot (r: ms{r <= cap}) (decreases (countdown remaining)) =
  if acc = 0 || acc >= cap || remaining <= 1 then (if acc < cap then acc else cap)
  else grow cap (mul64 acc 2) (sub32 remaining 1)

/// F#: `RetryDecision.backoffMs` — the backoff after `attempt` failed attempts, before jitter.
let backoff_ms (p: policy) (attempt: i32) : ms =
  grow (to_ms p.max_backoff) (to_ms p.initial_backoff) attempt

/// F#: `RetryDecision.jitteredMs` — the lower half of the backoff is fixed and the upper half scales with
/// the draw. `share` is `floor (float (backoff - half) * draw)`; out of range it is read as the nearer end.
let jittered_ms (backoff: ms) (share: i64) : ms =
  let half = div64 backoff 2 in
  let upper = sub64 backoff half in
  let drawn = if share < 0 then 0 else if upper < share then upper else share in
  add64 half drawn

/// The smaller of a value and its cap.
[@@ noextract_to "FSharp"]
let capped (cap: int) (x: int) : int = if x < cap then x else cap

/// `a * b` is at most `m` whenever `b` is at most `m / a`: the guard `rateLimitFloorMs` tests.
let product_within (a: pos) (b: nat) (m: nat)
  : Lemma (requires b <= m / a) (ensures op_Star a b <= m) =
  FStar.Math.Lemmas.lemma_mult_le_left a b (m / a);
  FStar.Math.Lemmas.multiply_fractions m a

/// `a * b` is above `m` whenever `b` is above `m / a`: the other direction of the same guard.
let product_beyond (a: pos) (b: nat) (m: nat)
  : Lemma (requires b > m / a) (ensures op_Star a b > m) =
  FStar.Math.Lemmas.lemma_mult_le_left a (m / a + 1) b;
  FStar.Math.Lemmas.distributivity_add_right a (m / a) 1;
  FStar.Math.Lemmas.euclidean_division_definition m a

/// F#: the product inside `rateLimitFloorMs` — the floor times the attempts made, tested against
/// `max_ms / floor` BEFORE it is multiplied, so the product is formed only when it fits. Its type says
/// what it answers: the exact product, or `max_ms` when the product is larger.
let scaled_floor (floor_ms: ms) (made: i64)
  : Pure ms (requires 1 <= made) (ensures fun r -> r == capped max_ms (op_Star floor_ms made)) =
  if floor_ms > 0 && made > div64 max_ms floor_ms then begin
    product_beyond floor_ms made max_ms;
    max_ms
  end
  else begin
    (if floor_ms > 0 then product_within floor_ms made max_ms);
    mul64 floor_ms made
  end

/// F#: `RetryDecision.rateLimitFloorMs` — the floor times the attempts made, for a 429 that carried no
/// retry-after; saturating at `max_ms`; zero otherwise.
let rate_limit_floor_ms (p: policy) (attempt: i32) (e: error) : ms =
  match e with
  | Transient status ONone ->
      (match p.rate_limit_floor with
       | ONone -> 0
       | OSome floor -> if status = 429 then scaled_floor (to_ms floor) (if 1 < attempt then attempt else 1) else 0)
  | _ -> 0

/// F#: `retryAfter error |> Option.map toMs |> Option.defaultValue 0L`.
let server_ms (e: error) : ms =
  match retry_after e with
  | OSome span -> to_ms span
  | ONone -> 0

/// F#: `max` on `int64`.
let max_of (a: ms) (b: ms) : ms = if a < b then b else a

/// F#: `RetryDecision.waitMs` — the largest of the jittered backoff, the server's retry-after and the
/// rate-limit floor.
let wait_ms (p: policy) (i: input) : ms =
  let backoff = jittered_ms (backoff_ms p i.attempt) i.jitter in
  max_of backoff (max_of (server_ms i.failure) (rate_limit_floor_ms p i.attempt i.failure))

/// F#: `RetryDecision.decide`.
let decide (p: policy) (i: input) : decision =
  if i.cancelled then Stop Cancelled
  else if i.chunk_delivered then Stop ChunkDelivered
  else if not (is_retryable i.failure) then Stop NotRetryable
  else if i.attempt >= p.max_attempts then Stop AttemptsExhausted
  else
    let wait = wait_ms p i in
    if add64 (to_ms i.elapsed) wait > to_ms i.deadline then Stop DeadlineReached
    else Wait (of_ms wait)

(* ───────────────────────────────────────────────────────────────────
   A run — the decisions `RetryLoop.run` takes over one call's failures.
   ─────────────────────────────────────────────────────────────────── *)

/// What the loop reads after one failed attempt: the error, the elapsed time, the jitter's share, and
/// the two stop flags.
type observation = {
  failed_with: error;
  at_elapsed: i64;
  drew: i64;
  was_cancelled: bool;
  had_delivered: bool;
}

/// How a run ended: the decision stopped it, or the attempt after the last observed failure succeeded.
type ending =
  | Stopped : why: stop_reason -> ending
  | Succeeded : ending

/// A run's account: the attempts made, each wait in whole milliseconds in order, and how it ended.
type account = {
  attempts: i32;
  waits: list ms;
  ended: ending;
}

/// The decision's input for the attempt numbered `attempt`, from what the loop observed.
let input_of (attempt: i32) (deadline: i64) (o: observation) : input =
  {
    attempt = attempt;
    failure = o.failed_with;
    elapsed = o.at_elapsed;
    deadline = deadline;
    jitter = o.drew;
    cancelled = o.was_cancelled;
    chunk_delivered = o.had_delivered;
  }

/// F#: `RetryLoop.run`'s sequence of decisions. `attempt` is the number of the attempt whose failure
/// heads `failures`; when none is left that attempt succeeded.
let rec run (p: policy) (deadline: i64) (attempt: i32) (failures: list observation)
  : Tot account (decreases failures) =
  match failures with
  | [] -> { attempts = attempt; waits = []; ended = Succeeded }
  | o :: rest ->
      (match decide p (input_of attempt deadline o) with
       | Stop why -> { attempts = attempt; waits = []; ended = Stopped why }
       | Wait span ->
           let later = run p deadline (add32 attempt 1) rest in
           { attempts = later.attempts; waits = to_ms span :: later.waits; ended = later.ended })

/// Whether the clock kept pace with the waits: each failure after a wait is read no earlier than the
/// failure before it plus that wait, in whole milliseconds. It holds of a host whose clock never goes
/// backwards and whose sleeper sleeps each wait in full.
let rec paced (p: policy) (deadline: i64) (attempt: i32) (failures: list observation)
  : Tot bool (decreases failures) =
  match failures with
  | [] -> true
  | o :: rest ->
      (match decide p (input_of attempt deadline o) with
       | Stop _ -> true
       | Wait span ->
           (match rest with
            | [] -> true
            | next :: _ ->
                add64 (to_ms o.at_elapsed) (to_ms span) <= to_ms next.at_elapsed
                && paced p deadline (add32 attempt 1) rest))

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Specification helpers — not extracted.
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 1"

/// The decimal value of a digit string, read after `acc`: no cap.
[@@ noextract_to "FSharp"]
let rec decimal_from (acc: nat) (cs: list i32)
  : Pure nat (requires all_digits cs) (ensures fun r -> r >= acc) (decreases cs) =
  match cs with
  | [] -> acc
  | c :: rest -> decimal_from (op_Star acc 10 + (c - 48)) rest

/// Two to the `n`.
[@@ noextract_to "FSharp"]
let rec pow2 (n: nat) : Tot pos (decreases n) = if n = 0 then 1 else op_Star 2 (pow2 (n - 1))

/// The doublings `backoffMs` applies after `attempt` failed attempts: one per attempt after the first.
[@@ noextract_to "FSharp"]
let doublings (attempt: int) : nat = if attempt > 1 then attempt - 1 else 0

/// The largest of three.
[@@ noextract_to "FSharp"]
let max3 (a b c: int) : int = if a < b then (if b < c then c else b) else (if a < c then c else a)

/// The sum of a run's waits.
[@@ noextract_to "FSharp"]
let rec sum_of (ws: list ms) : Tot nat (decreases ws) =
  match ws with
  | [] -> 0
  | w :: rest -> w + sum_of rest

/// How many waits a run took.
[@@ noextract_to "FSharp"]
let rec count (ws: list ms) : Tot nat (decreases ws) =
  match ws with
  | [] -> 0
  | _ :: rest -> 1 + count rest

/// Whether every wait of a run is at most `bound`.
[@@ noextract_to "FSharp"]
let rec each_at_most (bound: int) (ws: list ms) : Tot bool (decreases ws) =
  match ws with
  | [] -> true
  | w :: rest -> w <= bound && each_at_most bound rest

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Theorem family 1 — the classifier partitions.
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 1"

/// **`classify_partition`.** The classifier answers `Refused` exactly when the refusal marker is present;
/// otherwise `Transient` exactly when the status is 429 or at least 500, keeping the status and the
/// retry-after its header reads as; otherwise `Permanent`, keeping the status. It never answers `Network`.
let classify_partition (marker: bool) (status: i32) (header: opt (list i32))
  : Lemma (ensures (let e = classify marker status header in
                    (Refused? e <==> marker) /\
                    (Transient? e <==> (not marker /\ (status = 429 \/ status >= 500))) /\
                    (Permanent? e <==> (not marker /\ status <> 429 /\ status < 500)) /\
                    ~(Network? e) /\
                    (Transient? e ==> e == Transient status (try_retry_after header)) /\
                    (Permanent? e ==> e == Permanent status))) =
  ()

/// **`retry_classes`.** Every error is in exactly one of the four classes, and it is retry-worthy exactly
/// when that class is `Network` or `Transient`.
let retry_classes (e: error)
  : Lemma (ensures (is_retryable e <==> (Network? e \/ Transient? e)) /\
                   (not (is_retryable e) <==> (Permanent? e \/ Refused? e)) /\
                   (Network? e \/ Transient? e \/ Permanent? e \/ Refused? e) /\
                   ~(Network? e /\ Transient? e) /\ ~(Network? e /\ Permanent? e) /\
                   ~(Network? e /\ Refused? e) /\ ~(Transient? e /\ Permanent? e) /\
                   ~(Transient? e /\ Refused? e) /\ ~(Permanent? e /\ Refused? e)) =
  ()

/// **`classified_retryable`.** A response is retried exactly when it carries no refusal marker and its
/// status is 429 or at least 500.
let classified_retryable (marker: bool) (status: i32) (header: opt (list i32))
  : Lemma (ensures is_retryable (classify marker status header) <==>
                   (not marker /\ (status = 429 \/ status >= 500))) =
  ()

/// **`seconds_fold_saturates`.** Saturating at every digit is saturating once at the end: the fold answers
/// the smaller of the cap and the digits' decimal value.
let rec seconds_fold_saturates (acc: seconds) (cs: list i32)
  : Lemma (requires all_digits cs)
          (ensures seconds_fold acc cs == capped max_retry_after_seconds (decimal_from acc cs))
          (decreases cs) =
  match cs with
  | [] -> ()
  | c :: rest ->
      let next = op_Star acc 10 + (c - 48) in
      if max_retry_after_seconds < next then seconds_fold_saturates max_retry_after_seconds rest
      else seconds_fold_saturates next rest

/// **`retry_after_reads_header`.** A retry-after of one or more digits reads as exactly its decimal value
/// in seconds, or as `max_retry_after_seconds` when the value is larger; an absent header, an empty value
/// and a value with any other character read as absent.
let retry_after_reads_header (header: opt (list i32))
  : Lemma (ensures (match header with
                    | ONone -> try_retry_after header == ONone
                    | OSome cs ->
                        if Cons? cs && all_digits cs then
                          try_retry_after header ==
                          OSome (op_Star (capped max_retry_after_seconds (decimal_from 0 cs)) ticks_per_second)
                        else try_retry_after header == ONone)) =
  match header with
  | ONone -> ()
  | OSome cs -> if Cons? cs && all_digits cs then seconds_fold_saturates 0 cs else ()

#pop-options

(* ───────────────────────────────────────────────────────────────────
   The backoff — it doubles to the cap.
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 0"

/// **`grow_closed_form`.** The loop answers the backoff doubled once per remaining attempt after the
/// first, capped.
let rec grow_closed_form (cap: ms) (acc: doubling) (remaining: i32)
  : Lemma (ensures grow cap acc remaining == capped cap (op_Star acc (pow2 (doublings remaining))))
          (decreases (countdown remaining)) =
  let k = doublings remaining in
  if acc = 0 then ()
  else if acc >= cap then FStar.Math.Lemmas.lemma_mult_le_left acc 1 (pow2 k)
  else if remaining <= 1 then ()
  else begin
    grow_closed_form cap (op_Star acc 2) (remaining - 1);
    FStar.Math.Lemmas.paren_mul_right acc 2 (pow2 (k - 1))
  end

/// **`backoff_closed_form`.** The backoff after `attempt` failed attempts is the initial backoff doubled
/// `attempt - 1` times (an attempt below 1 reads as 1), capped at the backoff cap, both read in whole
/// milliseconds. It is therefore never above the cap and never negative.
let backoff_closed_form (p: policy) (attempt: i32)
  : Lemma (ensures backoff_ms p attempt ==
                   capped (to_ms p.max_backoff) (op_Star (to_ms p.initial_backoff) (pow2 (doublings attempt))) /\
                   backoff_ms p attempt <= to_ms p.max_backoff) =
  grow_closed_form (to_ms p.max_backoff) (to_ms p.initial_backoff) attempt

/// Two to the `n` never shrinks as `n` grows.
let rec pow2_monotone (n: nat) (m: nat)
  : Lemma (requires n <= m) (ensures pow2 n <= pow2 m) (decreases m) =
  if n = m then () else pow2_monotone n (m - 1)

/// **`backoff_monotone`.** The backoff never shrinks as attempts are made.
let backoff_monotone (p: policy) (earlier: i32) (later: i32)
  : Lemma (requires earlier <= later) (ensures backoff_ms p earlier <= backoff_ms p later) =
  backoff_closed_form p earlier;
  backoff_closed_form p later;
  pow2_monotone (doublings earlier) (doublings later);
  FStar.Math.Lemmas.lemma_mult_le_left (to_ms p.initial_backoff) (pow2 (doublings earlier)) (pow2 (doublings later))

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Theorem family 2 — the wait honours the server.
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 0 --ifuel 1"

/// **`rate_limit_floor_saturates`.** For a 429 that carried no retry-after, under a policy with a
/// rate-limit floor, the floor is the policy's floor times the attempts made (an attempt below 1 counts
/// as 1), saturating at the longest span; for every other failure and policy it is zero.
let rate_limit_floor_saturates (p: policy) (attempt: i32) (e: error)
  : Lemma (ensures (match e with
                    | Transient 429 ONone ->
                        (match p.rate_limit_floor with
                         | OSome floor ->
                             rate_limit_floor_ms p attempt e ==
                             capped max_ms (op_Star (to_ms floor) (if 1 < attempt then attempt else 1))
                         | ONone -> rate_limit_floor_ms p attempt e == 0)
                    | _ -> rate_limit_floor_ms p attempt e == 0)) =
  ()

/// **`wait_bounds`.** For every jitter share, the wait lies between the largest of HALF the backoff, the
/// server's retry-after and the rate-limit floor, and the largest of the WHOLE backoff and the same two.
/// Both ends are attained: a share of zero or less gives the lower, a share of the upper half or more the
/// upper. So the wait is never shorter than the server's retry-after or the floor, whatever the jitter.
let wait_bounds (p: policy) (i: input)
  : Lemma (ensures (let b = backoff_ms p i.attempt in
                    let s = server_ms i.failure in
                    let f = rate_limit_floor_ms p i.attempt i.failure in
                    let w = wait_ms p i in
                    max3 (b / 2) s f <= w /\ w <= max3 b s f /\
                    s <= w /\ f <= w /\ b / 2 <= w /\
                    w <= max3 (to_ms p.max_backoff) s f /\
                    (i.jitter <= 0 ==> w == max3 (b / 2) s f) /\
                    (i.jitter >= b - b / 2 ==> w == max3 b s f))) =
  ()

/// **`wait_monotone_in_jitter`.** A larger jitter share never shortens the wait.
let wait_monotone_in_jitter (p: policy) (i: input) (larger: i64)
  : Lemma (requires i.jitter <= larger)
          (ensures wait_ms p i <= wait_ms p ({ i with jitter = larger })) =
  ()

/// **`span_round_trip`.** The wait as a span is a signed 64-bit tick count, a whole number of
/// milliseconds, and reads back as the wait it was made from.
let span_round_trip (w: ms)
  : Lemma (ensures of_ms w == op_Star w ticks_per_ms /\ of_ms w <= int64_max /\ to_ms (of_ms w) == w) =
  ()

/// **`wait_honours_server`.** A `Wait` is the wait `wait_ms` computes, as a span. Read in whole
/// milliseconds it is never shorter than the server's retry-after, nor than the rate-limit floor. In ticks
/// it falls short of a retry-after by less than one millisecond, and not at all when the retry-after is a
/// whole number of milliseconds.
let wait_honours_server (p: policy) (i: input)
  : Lemma (ensures (match decide p i with
                    | Stop _ -> True
                    | Wait span ->
                        span == of_ms (wait_ms p i) /\
                        to_ms span == wait_ms p i /\
                        to_ms span >= server_ms i.failure /\
                        to_ms span >= rate_limit_floor_ms p i.attempt i.failure /\
                        (match retry_after i.failure with
                         | ONone -> True
                         | OSome r ->
                             to_ms span >= to_ms r /\
                             span > r - ticks_per_ms /\
                             (r % ticks_per_ms = 0 ==> span >= r)))) =
  ()

/// **`wait_honours_header`.** When the failure is a classified response whose retry-after header is one
/// or more digits, a `Wait` is at least the seconds the header carries, exactly, up to
/// `max_retry_after_seconds`.
let wait_honours_header (p: policy) (i: input) (status: i32) (cs: list i32)
  : Lemma (requires Cons? cs /\ all_digits cs /\ i.failure == classify false status (OSome cs))
          (ensures (match decide p i with
                    | Stop _ -> True
                    | Wait span ->
                        span >= op_Star (capped max_retry_after_seconds (decimal_from 0 cs)) ticks_per_second)) =
  retry_after_reads_header (OSome cs);
  wait_honours_server p i

(* ───────────────────────────────────────────────────────────────────
   Theorem family 3 — the deadline bounds it (one decision).
   Theorem family 4 — it stops on the declared conditions.
   ─────────────────────────────────────────────────────────────────── *)

/// **`wait_within_deadline`.** A `Wait` ends at or before the deadline, as the decision reads the elapsed
/// time, the wait and the deadline in whole milliseconds; so the wait alone is at most the deadline, in
/// milliseconds and, unless it is a wait of zero, in ticks. (A deadline below zero reads as zero, under
/// which a wait of zero is still taken: the one `Wait` a negative deadline admits.)
let wait_within_deadline (p: policy) (i: input)
  : Lemma (ensures (match decide p i with
                    | Stop _ -> True
                    | Wait span ->
                        to_ms i.elapsed + to_ms span <= to_ms i.deadline /\
                        (span <= i.deadline \/ span == 0))) =
  ()

/// **`stop_order`.** Each stop is answered exactly when its condition holds and no earlier one does, in
/// the fixed order: cancelled, a chunk delivered, a failure that is not retry-worthy, the attempts spent,
/// the wait passing the deadline. A `Wait` is answered exactly when none holds, and it is then the wait
/// `wait_ms` computes.
let stop_order (p: policy) (i: input)
  : Lemma (ensures (let d = decide p i in
                    let past = to_ms i.elapsed + wait_ms p i > to_ms i.deadline in
                    (d == Stop Cancelled <==> i.cancelled) /\
                    (d == Stop ChunkDelivered <==> (not i.cancelled /\ i.chunk_delivered)) /\
                    (d == Stop NotRetryable <==>
                       (not i.cancelled /\ not i.chunk_delivered /\ not (is_retryable i.failure))) /\
                    (d == Stop AttemptsExhausted <==>
                       (not i.cancelled /\ not i.chunk_delivered /\ is_retryable i.failure /\
                        i.attempt >= p.max_attempts)) /\
                    (d == Stop DeadlineReached <==>
                       (not i.cancelled /\ not i.chunk_delivered /\ is_retryable i.failure /\
                        i.attempt < p.max_attempts /\ past)) /\
                    (Wait? d <==>
                       (not i.cancelled /\ not i.chunk_delivered /\ is_retryable i.failure /\
                        i.attempt < p.max_attempts /\ not past)) /\
                    (Wait? d ==> d == Wait (of_ms (wait_ms p i))))) =
  ()

/// Whether a failure is a 429 that carried no retry-after: the one failure the rate-limit floor reads.
[@@ noextract_to "FSharp"]
let bare_429 (e: error) : bool =
  match e with
  | Transient status ONone -> status = 429
  | _ -> false

/// **`decide_reads_only_the_answer`.** The decision reads the failure through three things and nothing
/// else: whether it is retry-worthy, the retry-after it carries, and whether it is a 429 with none. Two
/// failures that agree on those three are decided alike on every input, whatever their kinds and
/// statuses. The failure is whatever the caller's classifier answered for the response, so a classifier
/// steers the decision through those three answers only, and every theorem of the decision and of a run
/// holds for every classifier.
let decide_reads_only_the_answer (p: policy) (i: input) (e1: error) (e2: error)
  : Lemma (requires is_retryable e1 = is_retryable e2 /\ retry_after e1 == retry_after e2 /\
                    bare_429 e1 = bare_429 e2)
          (ensures decide p ({ i with failure = e1 }) == decide p ({ i with failure = e2 })) =
  ()

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Theorem family 3, over a run — it terminates, and a paced run's
   waits sum to at most the deadline.
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 1"

/// **`run_is_bounded`.** Whatever the failures are, a run that starts at attempt `attempt` makes at least
/// that attempt and at most `max_attempts` of them, one attempt per wait, so it takes at most
/// `max_attempts - attempt` waits: the sequence of decisions terminates.
let rec run_is_bounded (p: policy) (deadline: i64) (attempt: i32) (failures: list observation)
  : Lemma (ensures (let a = run p deadline attempt failures in
                    a.attempts == attempt + count a.waits /\
                    attempt <= a.attempts /\
                    (a.attempts <= p.max_attempts \/ a.attempts == attempt) /\
                    (count a.waits <= p.max_attempts - attempt \/ count a.waits == 0)))
          (decreases failures) =
  match failures with
  | [] -> ()
  | o :: rest ->
      (match decide p (input_of attempt deadline o) with
       | Stop _ -> ()
       | Wait _ -> run_is_bounded p deadline (attempt + 1) rest)

/// **`every_wait_within_deadline`.** Every wait of a run is at most the deadline, read in whole
/// milliseconds, with no assumption about the clock.
let rec every_wait_within_deadline (p: policy) (deadline: i64) (attempt: i32) (failures: list observation)
  : Lemma (ensures each_at_most (to_ms deadline) (run p deadline attempt failures).waits)
          (decreases failures) =
  match failures with
  | [] -> ()
  | o :: rest ->
      (match decide p (input_of attempt deadline o) with
       | Stop _ -> ()
       | Wait _ -> every_wait_within_deadline p deadline (attempt + 1) rest)

#pop-options

// Fuel 2: the case of a last wait unfolds `run` over the one failure and over the empty rest.
#push-options "--fuel 2 --ifuel 1"

/// **`run_waits_within_deadline`.** CONDITIONAL on `paced`: over a run whose clock never goes backwards
/// and whose waits are each slept in full, the waits sum to at most the deadline less the elapsed time at
/// the first failure, read in whole milliseconds. So a caller's total wait is at most the deadline.
let rec run_waits_within_deadline (p: policy) (deadline: i64) (attempt: i32) (failures: list observation)
  : Lemma (requires paced p deadline attempt failures)
          (ensures (let ws = (run p deadline attempt failures).waits in
                    sum_of ws <= to_ms deadline /\
                    (match failures with
                     | [] -> sum_of ws == 0
                     | o :: _ -> sum_of ws == 0 \/ sum_of ws <= to_ms deadline - to_ms o.at_elapsed)))
          (decreases failures) =
  match failures with
  | [] -> ()
  | o :: rest ->
      (match decide p (input_of attempt deadline o) with
       | Stop _ -> ()
       | Wait _ ->
           (match rest with
            | [] -> ()
            | _ :: _ -> run_waits_within_deadline p deadline (attempt + 1) rest))

#pop-options
