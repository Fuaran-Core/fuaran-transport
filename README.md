# Fuaran.Transport

The HTTP seam of the Fuaran stack: the request, the response, the transport interface and its error, a streaming
response, and one retry loop over a pure retry decision, declared once so that every client is built over the same seam.

Apache-2.0. See `LICENSE` and `NOTICE`.

## What is in the package

One package, `Fuaran.Transport`, which references FSharp.Core and nothing else. Its source ships under `fable/` in the
package, so a Fable application compiles it from source; the repository's gate runs the whole shared suite under Fable.

- **`HttpRequest`, `HttpResponse`, `Headers`.** Host-agnostic records over FSharp.Core and primitive types. A header
  name matches case-insensitively. A response keeps every header the host received.
- **`IHttpTransport`.** What a host implements: `Send` answers the whole response; `Stream` delivers a success body to a
  chunk callback as it arrives and answers the status and headers. `HttpTransport.ofSend` builds both from a buffering
  send.
- **`TransportError`.** `Network`, `Transient` (a 429 or a 5xx, with the server's retry-after), `Permanent` and
  `Refused` (a local outbound budget said no). `TransportError.classify` reads a non-success response; the HTTP errors
  keep the whole response, so its headers reach the caller.
- **`EventStream`.** One incremental `text/event-stream` parser: feed it chunks, wherever their boundaries fall, and it
  answers `ServerEvent`s. `EventStream.reader` turns it into a chunk callback.
- **`RetryDecision.decide`.** The retry decision as a pure, total function: the attempt, the error, the elapsed time,
  the deadline, a jitter draw and the two stop flags in; `Wait span` or `Stop reason` out.
- **`RetryLoop.run` and `HttpCall`.** The one retry loop, a thin driver over the decision. Its clock, sleep, jitter
  source and cancellation are a `RetryHost` argument (`RetryHost.system token` is the real one). It honours the
  server's retry-after, stops when cancelled (also during a sleep), keeps to the call's overall deadline, never retries
  once a streaming response has delivered a chunk, and sends the call's idempotency key on every attempt.

```fsharp
open System.Threading
open Fuaran.Transport

let call =
    { HttpCall.ofRequest (HttpRequest.post "/v1/things" [ "Authorization", "Bearer ..." ] "{}") with
        IdempotencyKey = Some "4f0c..."
        Deadline = System.TimeSpan.FromSeconds 30.0 }

let send (transport: IHttpTransport) (token: CancellationToken) =
    HttpCall.send (RetryHost.system token) RetryPolicy.defaults transport call
```

## Building and checking

`pwsh ./run.ps1` runs the whole gate: tool restore, the publication-boundary sweep, Fantomas, the build, the package and
its suite on .NET, and the suite under Fable on Node. It needs PowerShell 7, git, the .NET SDK `global.json` pins and
Node 22 or later. `-SkipFormat`, `-SkipBuild`, `-SkipTests` and `-SkipFable` skip a stage while iterating.

The design decisions are in `DECISIONS.md`; the version record is `STABILITY.md`.
