# Stability

The version record of `Fuaran.Transport`. The package ships at the one `<Version>` in `Directory.Build.props`. Newest
first.

## How a change moves the version

The public surface is every public type and module of the package: `Headers`, `HttpRequest`, `HttpResponse`,
`IHttpTransport`, `HttpTransport`, `TransportError`, `ServerEvent`, `EventStreamState`, `EventStream`, `RetryPolicy`,
`StopReason`, `RetryDecision`, `RetryInput`, `RetryHost`, `RetryFailure`, `RetryLoop`, `HttpCall`.

- **A new case of a closed union** (`TransportError`, `StopReason`, `RetryDecision`) breaks every exhaustive match over
  it, and **a new field of a record** breaks every construction of it. Both are breaking, though both are additions,
  and move the minor version while this repository is on 0.x.
- **A new member of `IHttpTransport`** breaks every host's implementation: breaking.
- **A change to what the retry decision answers for an input it already accepted** changes every caller's behaviour:
  breaking, and recorded in `DECISIONS.md`.
- **A new function beside the existing ones,** or a new field in the opaque `EventStreamState`, is additive.

A draft slot (untagged, unpublished) carries an additive change without moving its number; a change of a higher class
than the slot already holds advances it.

## 0.1.0 — draft

The first version, cut by fuaran-core#769. Untagged and unpublished: the release is requested, and the tag and the
publish are recorded acts. It holds:

- The seam: `HttpRequest`, `HttpResponse`, `Headers` (`sameName`, `tryFind`, `set`), `HttpRequest.post`, `.get`,
  `.withHeader`, `HttpResponse.isSuccess`, `.tryHeader`, and `IHttpTransport` with `Send` and `Stream`, and
  `HttpTransport.ofSend` (DECISIONS D1, D2).
- The error: `TransportError` (`Network`, `Transient`, `Permanent`, `Refused`), with `classify`, `tryRetryAfter`,
  `isRetryable`, `retryAfter`, `response`, `toMessage`, `RefusedHeader` and `MaxRetryAfterSeconds` (D3).
- The event-stream parser: `ServerEvent`, the opaque `EventStreamState`, `EventStream.initial`, `.feed` and `.reader`
  (D2).
- The retry decision: `RetryPolicy` (`defaults`, `noRetry`, `validate`), `StopReason`, `RetryDecision`, `RetryInput`
  and `RetryDecision.decide`, with its parts `toMs`, `backoffMs`, `jitteredMs`, `rateLimitFloorMs`, `waitMs`,
  `MaxMilliseconds` and `longest` (D4).
- The retry loop: `RetryHost` (`system`), `RetryFailure`, `RetryLoop.run`, `HttpCall` (`ofRequest`, `request`, `send`,
  `stream`, `events`, `IdempotencyKeyHeader`) (D5).

Dependencies: FSharp.Core 10.1.300.
