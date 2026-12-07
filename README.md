# Fuaran.Transport

The HTTP seam of the Fuaran stack: the request, the response, the transport interface and its error, a streaming
response, and one retry loop over a pure retry decision, declared once so that every client is built over the same seam.

Apache-2.0. See `LICENSE` and `NOTICE`.

## What is in the package

One package, `Fuaran.Transport`, which references FSharp.Core and nothing else. Its source ships under `fable/` in the
package, so a Fable application compiles it from source; the repository's gate runs the whole shared suite under Fable.

- **`HttpRequest`, `HttpResponse`, `Headers`.** Host-agnostic records over FSharp.Core and primitive types. A header
  name matches case-insensitively. A response keeps every header the host received.
- **`HttpByteRequest`, `HttpByteResponse`, `HttpByteStream`.** The same with a body of bytes (a `Uint8Array` under
  Fable). A byte stream is answered at its head: `Next` pulls the body chunk by chunk as it arrives, and `Abandon`
  closes the response and the connection under it, after which no chunk is delivered.
- **`IHttpTransport`.** What a host implements: `Send` answers the whole response; `Stream` delivers a success body to a
  chunk callback as it arrives and answers the status and headers; `SendBytes` and `StreamBytes` are the same with byte
  bodies, the stream as a pull reader. `HttpTransport.ofSendBytes` builds all four from a buffering byte send;
  `HttpTransport.ofSend` builds the text members from a buffering text send.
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
  once a streaming response has delivered a chunk, and sends the call's idempotency key on every attempt. A call reads
  each non-success response through a classifier: `TransportError.classify` for `send` and `stream`, the caller's own
  for `sendWith` and `streamWith`, so a caller can say that a given response is, or is not, worth another attempt.
  `HttpCall.sendBytes` and `streamBytes` run a byte call (`HttpByteCall`); a stream is answered at a success head and
  is never sent again after it.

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
its suite on .NET, the suite under Fable on Node, and the proof leg. It needs PowerShell 7, git, the .NET SDK
`global.json` pins and Node 22 or later; the proof leg downloads the proof kit and the prover it pins on first use, each
verified against its sha256. `-SkipFormat`, `-SkipBuild`, `-SkipTests`, `-SkipFable` and `-SkipProofs` skip a stage
while iterating.

The design decisions are in `DECISIONS.md`; the version record is `STABILITY.md`.

## What is proved

The retry decision and the error classifier are modelled in F\* (`proofs/RetryModel.fst`) and the model is checked by
the gate. Four families of theorems hold of it: the classifier partitions (every response is in exactly one retry
class, and the retry-after of digits reads as exactly its seconds); the wait honours the server (for every jitter, a
wait is never shorter than the server's retry-after or the rate-limit floor, read in whole milliseconds); the deadline
bounds it (a wait ends at or
before the deadline, the sequence of decisions makes at most the policy's attempts, and on a host whose clock and
sleeper keep time the waits sum to at most the deadline); and it stops on the declared conditions, in the declared
order. No arithmetic in the model can overflow. The decision reads a failure through its retry class, its retry-after
and whether it is a 429 with none, and nothing else, so the theorems about the decision hold for any classifier a
caller supplies.

The theorems are about the model. What ties the model to the code that ships is a differential: the model's extraction
runs beside `RetryDecision.decide`, `TransportError.classify` and `RetryLoop.run` over generated inputs, on .NET and
under Fable, and must answer alike. [`proofs.json`](proofs.json) is the whole account, one row per claim: what is
proved, what is only tested, what is assumed (the floating-point jitter, the host's clock) and what is policy, each
with what it does not cover. [`proofs/README.md`](proofs/README.md) says how the leg runs.
