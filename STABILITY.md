# Stability

The version record of `Fuaran.Transport`. The package ships at the one `<Version>` in `Directory.Build.props`. Newest
first.

## How a change moves the version

The public surface is every public type and module of the package: `Headers`, `HttpRequest`, `HttpResponse`,
`HttpByteRequest`, `HttpByteResponse`, `HttpByteStream`, `IHttpTransport`, `HttpTransport`, `TransportError`,
`ServerEvent`, `EventStreamState`, `EventStream`, `RetryPolicy`, `StopReason`, `RetryDecision`, `RetryInput`,
`RetryHost`, `RetryFailure`, `RetryLoop`, `HttpCall`, `HttpByteCall`.

- **A new case of a closed union** (`TransportError`, `StopReason`, `RetryDecision`) breaks every exhaustive match over
  it, and **a new field of a record** breaks every construction of it. Both are breaking, though both are additions,
  and move the minor version while this repository is on 0.x.
- **A new member of `IHttpTransport`** breaks every host's implementation: breaking.
- **A change to what the retry decision answers for an input it already accepted** changes every caller's behaviour:
  breaking, and recorded in `DECISIONS.md`.
- **A correction** brings the implementation to what its documentation already said, on inputs where it departed from
  it, with the public surface unchanged name for name: a fix, which moves the patch version. 0.1.1 was one (D10).
- **A new function beside the existing ones,** or a new field in the opaque `EventStreamState`, is additive.

A draft slot (untagged, unpublished) carries an additive change without moving its number; a change of a higher class
than the slot already holds advances it.

## 0.2.1

A correction. Released: tagged `v0.2.1` and published to nuget.org on 2026-12-08. The public surface is that of 0.2.0, name for name: no .NET
surface moved, and a .NET consumer sees no change. It holds one fix (DECISIONS D15):

- **The library's internal UTF-8 helper no longer shadows a consumer's module.** The helper was an internal module named
  `Utf8`. Under Fable the package compiles from its sources and `internal` is not enforced, so a consumer compiled
  under Fable that opens `Fuaran.Transport` and has a `Utf8` module of its own found `Utf8.decode` resolved to the
  library's. The helper is now `TransportUtf8`. A shared case in the Node runner declares its own `Utf8` beside
  `open Fuaran.Transport`; under the old name its transpile fails.

## 0.2.0

Breaking, cut by fuaran-core#785. Released: tagged `v0.2.0` and published to nuget.org on 2026-12-07. `IHttpTransport` gains two members, so every
host that implements it must add them; the table above counts that as breaking, which moves the minor version on 0.x.
Callers of the existing functions change nothing: `Send`, `Stream`, `HttpCall.send`, `.stream` and `.events` answer as
in 0.1.1. It holds:

- **Byte bodies each way** (DECISIONS D11). `HttpByteRequest` (`post`, `withHeader`, `ofText`) and `HttpByteResponse`
  (`isSuccess`, `toText`), and `IHttpTransport.SendBytes`. `HttpTransport.ofSendBytes` builds a whole transport over a
  buffering byte send, its text members through UTF-8; `HttpTransport.ofSend`'s byte members raise
  `NotSupportedException`.
- **A byte stream that can be abandoned** (D12). `IHttpTransport.StreamBytes` answers an `HttpByteStream` at its head:
  `Next` pulls the body chunk by chunk and `Abandon` closes it. `HttpByteStream.guard` holds the reader's guarantees:
  no empty chunk, no chunk after `Abandon`, the host's `Abandon` reached once, and a cancelled read abandons the
  stream.
- **A classifier on a call** (D13). `HttpCall.sendWith` and `.streamWith` take the function that reads a non-success
  response as the attempt's error; `send` and `stream` pass `TransportError.classify`. `HttpByteCall` (`ofRequest`),
  `HttpCall.byteRequest`, `.sendBytes` and `.streamBytes` run a byte call under the retry loop; a stream is answered at a
  success head and never retried after it.
- **The model** states the decision over the classifier's answer (`decide_reads_only_the_answer`), and the differential
  generates the answers a caller's classifier may give. The generated oracle project is not packable (D14).

Dependencies: FSharp.Core 10.1.300, unchanged.

## 0.1.1

A correction, cut by fuaran-core#777. Released: tagged `v0.1.1` and published to nuget.org on 2026-12-07, the first
version of the package there. The public surface is that
of 0.1.0, name for name. It holds one fix (DECISIONS D10):

- **`RetryDecision.toMs`, `RetryDecision.longest` and the span of a `Wait` are exact.** 0.1.0 read a span, and built
  a wait, through a double of milliseconds. On .NET that was off by one millisecond for some spans longer than about
  thirty years, so a wait could be a millisecond shorter than the server's retry-after, and `longest` was 336 ticks
  short of `MaxMilliseconds`. Under Fable a span past the 64-bit range read as a negative count, and an infinite span
  or one that is not a number raised, where the decision is documented to raise for no input. Every span now reads
  as the documented whole milliseconds, truncated toward zero and saturating at `longest`, on both hosts.

This changes what the decision answers only for inputs on which 0.1.0 departed from its own documentation, so it is
recorded as a fix and not as a change of contract. The decision and the classifier are now held to a checked model
(`proofs.json`); the proof leg ships nothing in the package.

## 0.1.0

The first version, cut by fuaran-core#769 and tagged `v0.1.0`. It was never published: 0.1.1 supersedes it. It holds:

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
