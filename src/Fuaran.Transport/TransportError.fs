// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Transport

open System

/// Why one attempt at an outbound HTTP call failed, independent of what was called. Every value is in exactly one retry
/// class: `Network` and `Transient` may be retried, `Permanent` and `Refused` may not (`TransportError.isRetryable`).
[<RequireQualifiedAccess>]
type TransportError =
    /// No response arrived, or its body was cut off: a refused connection, a reset, a failed name lookup, a timeout.
    | Network of message: string
    /// A 429 or any 5xx status. `retryAfter` is the server's retry-after, when it sent one in the delta-seconds form.
    /// The whole response is kept, so its headers reach the caller.
    | Transient of response: HttpResponse * retryAfter: TimeSpan option
    /// Any other non-success status: the same request would fail the same way. The whole response is kept.
    | Permanent of response: HttpResponse
    /// The caller's own outbound budget refused the call before any byte left the process. Not retried: the budget,
    /// not the server, said no.
    | Refused of reason: string

/// Classification of responses, and readers over `TransportError`.
[<RequireQualifiedAccess>]
module TransportError =

    /// The response header an outbound-budget decorator sets on the response it synthesises when it refuses a call
    /// locally. Its presence makes the response `Refused` rather than `Transient`, so a spent quota is not retried.
    /// The body carries the reason.
    [<Literal>]
    let RefusedHeader = "X-Outbound-Refused"

    /// The longest retry-after read, in seconds: a longer value is read as this one rather than overflow a span.
    [<Literal>]
    let MaxRetryAfterSeconds = 999_999_999

    /// The server's retry-after, in its delta-seconds form: one or more ASCII digits, a whole number of seconds,
    /// surrounding whitespace ignored. It is parsed by hand, so both hosts read the same strings the same way. The
    /// HTTP-date form needs a clock this pure function does not hold, so it reads as absent and the retry policy's own
    /// backoff applies; so does a malformed value. A value above `MaxRetryAfterSeconds` reads as that.
    let tryRetryAfter (headers: (string * string) list) : TimeSpan option =
        match Headers.tryFind "Retry-After" headers with
        | Some raw ->
            let digits = raw.Trim()

            if digits.Length > 0 && digits |> Seq.forall (fun c -> c >= '0' && c <= '9') then
                let seconds =
                    digits
                    |> Seq.fold (fun acc c -> min (int64 MaxRetryAfterSeconds) (acc * 10L + int64 (int c - int '0'))) 0L

                Some(TimeSpan.FromSeconds(float seconds))
            else
                None
        | None -> None

    /// Classify a non-success response: the budget's refusal marker first, then 429 or any 5xx as `Transient` with the
    /// server's retry-after, and every other status `Permanent`. Callers pass non-success responses only.
    let classify (response: HttpResponse) : TransportError =
        match Headers.tryFind RefusedHeader response.Headers with
        | Some _ -> TransportError.Refused response.Body
        | None when response.StatusCode = 429 || response.StatusCode >= 500 ->
            TransportError.Transient(response, tryRetryAfter response.Headers)
        | None -> TransportError.Permanent response

    /// Whether another attempt could succeed.
    let isRetryable (error: TransportError) : bool =
        match error with
        | TransportError.Network _
        | TransportError.Transient _ -> true
        | TransportError.Permanent _
        | TransportError.Refused _ -> false

    /// The server's retry-after the failure carried, when it carried one.
    let retryAfter (error: TransportError) : TimeSpan option =
        match error with
        | TransportError.Transient(_, wait) -> wait
        | TransportError.Network _
        | TransportError.Permanent _
        | TransportError.Refused _ -> None

    /// The response the failure carried, when a response arrived.
    let response (error: TransportError) : HttpResponse option =
        match error with
        | TransportError.Transient(response, _)
        | TransportError.Permanent response -> Some response
        | TransportError.Network _
        | TransportError.Refused _ -> None

    /// A one-line rendering for logs.
    let toMessage (error: TransportError) : string =
        match error with
        | TransportError.Network message -> $"Transport failure: {message}"
        | TransportError.Transient(response, Some wait) ->
            $"Transient HTTP {response.StatusCode} (retry after {int wait.TotalSeconds} s): {response.Body}"
        | TransportError.Transient(response, None) -> $"Transient HTTP {response.StatusCode}: {response.Body}"
        | TransportError.Permanent response -> $"HTTP {response.StatusCode}: {response.Body}"
        | TransportError.Refused reason -> $"Outbound budget refused the call: {reason}"
