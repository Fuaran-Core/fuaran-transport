# Decisions

The design decisions of `Fuaran.Transport`, newest last. Each records what was decided, what was considered, and why.
A later decision that changes one says so and names it; an entry is never rewritten.

## D1 — The HTTP seam is declared here, once, and the package references FSharp.Core alone (2026-12-07, fuaran-core#769)

**Decided.** The request, the response, the transport interface, the transport error and its classifier, the
event-stream parser, the retry decision and the retry loop live in this one package. Two copies of the seam existed
before it, field for field identical, in downstream code; neither carried a streaming body, so streaming callers went
around the seam, and their retry loops differed, which is where the defects were: one discarded the server's
retry-after before its retry runner saw it, and a browser transport answered no response headers. A consumer takes this
package and deletes its copy.

**Dependencies: FSharp.Core, and nothing else.** The ceiling is FSharp.Core and `Fuaran.Core.Wire`: the seam needs no
HTTP type from anywhere, and Core's wire package is the one other dependency the family admits. Nothing here needs it.
A body is text, and the seam neither reads nor writes JSON: that is the caller's, above the seam. A test pins the
packed nuspec's dependency set at exactly FSharp.Core, and fails if it ever leaves the ceiling.

**Fable-clean.** The source ships under `fable/` in the package. The gate transpiles the shared suite, which reaches the
library by project reference, and runs it under Node: both hosts run the same cases. The two members Fable's base
library lacks are fenced: the system host's clock is a stopwatch on .NET and the wall clock under Fable, and a sleep's
cancellation registration is disposed on .NET only.

## D2 — A streaming response is a chunk callback, and the event-stream parser is pure and incremental (2026-12-07, fuaran-core#769)

**Decided.** `IHttpTransport` has two members. `Send` answers the whole response. `Stream(request, onChunk)` delivers
a success body to `onChunk` as it arrives, in order, each chunk once, and answers the status and headers with an empty
body; a non-success body is read whole into the answer, and `onChunk` is not called, so the classifier sees an error
response the same way on both paths. A body cut off part way is raised, as a missing response is.

**Chunks are text.** A host decodes its bytes (a .NET host through a stream reader, a browser through a text decoder),
which is where an encoding boundary inside a multi-byte character is handled. A byte callback would push that into
every caller.

**The callback is synchronous.** Considered: `string -> Async<unit>`, which would let a slow consumer hold the reader
back. Rejected for now: no consumer of the seam applies back-pressure, and every host can deliver a synchronous
callback; an asynchronous one would be a new member, an additive change.

**One parser.** `EventStream.feed` takes the state and a chunk and answers the next state and the events the chunk
completed. It reads the stream as the HTML living standard's event-stream interpretation does: CR LF, LF and CR end a
line wherever the chunk boundaries fall (a CR closing one chunk and an LF opening the next are one break); a leading
byte order mark is skipped; a comment line is skipped; one leading space leaves a value; `event`, `data` and `id` are
read; an unfinished event is discarded. `retry` is ignored: it sets a reconnection delay, and nothing here reconnects.
A test holds that the events do not depend on where the chunks were cut. The state is opaque, so a field it later
gains is additive.

## D3 — The transport error keeps the whole response and the server's retry-after (2026-12-07, fuaran-core#769)

**Decided.** `TransportError` has four cases. `Network` (no response, or a body cut off) and `Transient` (a 429 or any
5xx) may be retried; `Permanent` (any other non-success status) and `Refused` (a local outbound budget said no) may
not. Every error is in exactly one of the two classes. `Transient` and `Permanent` carry the whole `HttpResponse`, so
its headers reach the caller on the error path too; `Transient` carries the retry-after the classifier read.

**The status rule** is 429 or any 5xx transient, every other status permanent: the rule the earlier copies held, so a
consumer migrates without a change in what it retries.

**Retry-after** is read in its delta-seconds form, one or more ASCII digits, parsed by hand so both hosts read the same
strings the same way. A value above `MaxRetryAfterSeconds` reads as that, rather than overflow a span. The HTTP-date
form needs a clock the pure classifier does not hold and reads as absent, so the policy's own backoff applies.

**The refusal marker** is the response header `X-Outbound-Refused`, which a budget decorator sets on the response it
synthesises when it refuses a call; its presence makes the response `Refused` whatever its status.

**Considered: an `Exhausted` case** wrapping the last error, as one earlier copy had. Rejected: it made the error type
both a per-attempt classification and a loop outcome, and an exhausted error is in no retry class. The loop answers a
`RetryFailure` instead, carrying the stop reason, the attempts made and the last error.

## D4 — The retry decision is a pure, total function (2026-12-07, fuaran-core#769)

**Decided.** `RetryDecision.decide policy input` answers `Wait span` or `Stop reason`. Every input is an argument: the
attempts made, the error, the elapsed time, the deadline, a jitter draw, and whether the caller cancelled and whether a
streaming response delivered a chunk. It reads no clock, draws no random number and raises no exception, for any input:
spans are read at whole-millisecond precision, truncated toward zero, a negative span reads as zero, a span beyond
`TimeSpan.MaxValue` in whole milliseconds reads as that, the jitter draw is clamped to [0, 1] with NaN read as 0, and
every product saturates rather than overflows. It is written to be modelled and proved (fuaran-core#777).

**The stops, in order; the first that holds is the answer:** cancelled; a chunk delivered; an error that is not
retry-worthy; the attempts spent (`Attempt >= MaxAttempts`).

**Otherwise the wait** is the largest of three: the backoff (`InitialBackoff` doubled for each attempt after the
first, capped at `MaxBackoff`) with its jitter; the server's retry-after; and, for a 429 that carried no retry-after,
the policy's `RateLimitFloor` times the attempts made. The jitter keeps the lower half of the backoff and scales the
upper half by the draw, so the jittered backoff lies in [backoff / 2, backoff] and a non-zero backoff never fires at
once. **And when the wait would end past the deadline** (`Elapsed + wait > Deadline`), the decision stops instead; a
wait ending exactly at the deadline is taken. So the wait is never shorter than the server's retry-after, for any draw,
and the caller's total wait is bounded by the deadline.

**The cap does not cap the server.** One earlier copy ended the loop when a retry-after exceeded `MaxBackoff`. Here the
call's deadline bounds every wait, the server's included, so a caller who will wait an hour says so with its deadline,
and one who will not is stopped by it.

**Considered: a per-attempt timeout on the policy.** Left out: a timeout for one attempt is a property of the host's
transport (its HTTP client's own timeout), and the overall deadline is the bound the loop needs.

## D5 — The one retry loop takes its effects as arguments (2026-12-07, fuaran-core#769)

**Decided.** `RetryLoop.run host policy deadline attempt` is a thin driver over the decision. `RetryHost` carries the
four effects: a monotonic `Clock`, a `Sleep` that answers `false` when cancellation cut it short, a `Jitter` draw and
`IsCancelled`. A test hands it a virtual clock and a sleeper that records each wait and returns at once, so no rule is
tested by waiting on a real clock. `RetryHost.system token` is the real host.

**The rules, each a named test:** the server's retry-after is honoured (the decision's wait); cancellation is read
before every attempt and after every failure, and a sleep that answers `false` stops the loop on its own answer; no
wait is begun that would end past the deadline, measured on the host's clock from the start of `run`; once a streaming
response has delivered a non-empty chunk the call is never retried; and `HttpCall` builds the request once, with the
call's idempotency key in the `Idempotency-Key` header, so every attempt sends the same key. An exception from an
attempt is that attempt's `Network` error.

**The loop is generic in its result,** and `HttpCall.send`, `.stream` and `.events` are its HTTP uses: a success
status is the answer, any other is classified. `events` is `stream` with the body read by `EventStream.reader`, so no
caller frames an event stream for itself.

## D6 — The gate sweeps every file against the publication boundary (2026-12-07, fuaran-core#769)

**Decided.** `run.ps1`'s boundary stage reads every tracked file and every untracked file git does not ignore, line by
line, against the rules in `tests/Fuaran.Transport.Tests/publication-boundary.json`: the vocabulary of private
neighbours a public repository must not carry. Each rule must first match its own example, so a rule cannot be edited
into silence, and the rule file is the one file the sweep skips. Phase citations are not vocabulary and are not swept.
Because the sweep reads every file, `gate-reads.json` claims every file, and nothing in the repository is gate-inert.

**Considered: sweeping commit messages too.** Left out of the gate: which commits a checkout holds depends on how it
was cloned (a shallow clone holds one), so the stage would read different text on different machines. Commit messages
are held to the same vocabulary when they are written.

## D7 — A dispatched run of the publish workflow on a branch is a rehearsal and publishes nothing (2026-12-07, fuaran-core#769)

**Decided.** `.github/workflows/publish-packages.yml` runs on a `v*` tag push and on `workflow_dispatch`. Its login
and push steps run only when the ref is a `v*` tag. So a dispatched run on a tag ref re-runs the publish for that tag,
and a dispatched run on a branch ref is a rehearsal: it gates and packs the commit, and publishes nothing. A release
can therefore be rehearsed on the exact commit it will be tagged from, and no run can publish an untagged version.

## D8 — The decision and the classifier are held to a checked model, on the proof kit's generated leg (2026-12-07, fuaran-core#777)

**Decided.** `proofs/RetryModel.fst` models `TransportError.classify`, its retry-after reader and its two readers, and
`RetryDecision.decide` with every part it is built from, clause for clause, and the gate checks it. The leg is the
Fuaran.Core proof kit: one release asset pinned by sha256 (`proofs/proofs-kit.json`), which brings the engine and the
prover's own pin. `proofs/oracle/` holds what the prover's extractor writes, byte for byte, and the test host runs it
beside the shipped functions (`Proofs.Oracle`), on .NET and under Fable. `proofs.json` is the claims ladder, held to
the tree by `Proofs.Ladder`.

**The gate runs the leg; the publish workflow does not.** `run.ps1` gains a `proofs` stage and `-SkipProofs`. The
workflow passes `-SkipProofs`: the leg needs the prover, and the release's own local gate runs it on the commit to be
tagged. The workflow still runs the differential and the ladder, which are cases of the suite and need no prover.

**The SDK pin is unchanged.** The generated oracle project builds as generated under `rollForward: latestFeature`, so
`global.json` keeps the baseline. The kit's older leg compiles a hand-written runtime floor with a compiler flag a
later SDK removes, and a repository on that leg holds its SDK at `latestPatch` for it; this repository is on the
generated leg and needs no such hold.

**The Fable side is taken.** The kit's leg transpiles the extraction over a stand-in for the prover's support library,
which the leg derives and holds, and runs it under Node; a fingerprint over a fixed corpus holds that run to the .NET
one. The cost is one small project and a second or two of gate, and it is what lets the differential run under Fable,
where a span is a double and the decision's reading of one is a different piece of code (D10).

## D9 — What the model takes as given, and what the theorems therefore say (2026-12-07, fuaran-core#777)

**Spans are tick counts; the decision computes in whole milliseconds.** The model's span is a signed 64-bit count of
100 ns ticks, and its reading in whole milliseconds, its backoff, its floor, its maximum and its stops are
definitions, not parameters. Every arithmetic operation in it is one of six checked operators whose precondition is
that the exact result fits, so the model type-checking is the proof that nothing overflows.

**The jitter is the one thing not modelled.** The shipped jitter multiplies in floating point. The model takes the
result, the draw's share of the backoff's upper half in whole milliseconds, as an integer argument, clamps it, and
proves every theorem for every share. That the floating-point expression answers a share in range is stated as an
assumption in the ladder (`jitter-share-in-range`) and exercised by the differential, which for a dyadic draw computes
the share with its own integer arithmetic. Considered: modelling IEEE 754 doubles. Left out: the theorems do not
depend on which share is drawn, only on its range.

**Three statements are sharper than "the wait honours the server and the deadline bounds it".**
- *A wait is never shorter than the retry-after in whole milliseconds*, and never shorter in ticks than a retry-after
  that is a whole number of milliseconds. A retry-after with a part of a millisecond is read truncated; the classifier
  reads whole seconds, so no classified response has one.
- *A wait ends at or before the deadline in whole milliseconds.* The elapsed time is read truncated, so in ticks a
  wait can end up to a millisecond past it. A deadline at or below zero reads as zero, under which a wait of zero is
  still answered when nothing has elapsed.
- *The waits of a run sum to at most the deadline on a paced host only.* The decision bounds each wait against the
  elapsed time it is handed; the sum is bounded when the clock never goes backwards and every wait is slept in full.
  The theorem carries that as its hypothesis (`paced`), the ladder names it a premise of the host, and the test host
  shows the conclusion fail on a host whose sleeper returns without the clock moving. On .NET the system host's clock
  is the stopwatch; under Fable it is the wall clock (D1), which a time change moves.

**What differs from the earlier statement of this proof.** That statement was written for a retry loop with a
deterministic floating-point backoff, which gave up when a retry-after exceeded the backoff cap and whose total wait
was bounded by the attempts times that cap. D4's decision takes its jitter, clock reading and deadline as arguments,
computes in integers, never caps the server and is bounded by the deadline, so the theorems are restated for it and
none is carried over unchanged.

## D10 — A span is read, and a wait built, in integers (2026-12-07, fuaran-core#777)

**Decided.** `RetryDecision.toMs` divides the tick count on .NET, and a `Wait` and `longest` are built from tick
counts. Under Fable, where a span is a double of milliseconds, the double is compared before it is converted: a span
at or past `longest` reads as `longest`, one below a millisecond (a negative, or one that is not a number) as zero.

**What it corrects.** 0.1.0 read `span.TotalMilliseconds`, a double, and built a wait with `FromMilliseconds`. The
differential found three departures from D4, each first shown red by a test and each a named case now:
- on .NET, from about 9.4e15 ticks (thirty years) a span could read one millisecond long, and from about 1.4e13 ms a
  wait could come back one millisecond short, so a wait could be shorter than the server's retry-after;
- on .NET, `longest` was 336 ticks short of `MaxMilliseconds` whole milliseconds;
- under Fable, a span past the 64-bit range read as a negative count, and an infinite span or one that is not a number
  raised, though D4 says the decision raises for no input. An infinite deadline is a natural way for a JavaScript
  caller to say "none".

**Version.** The public surface does not change and the documented contract does not change; the implementation is
brought to it. So the version moves to 0.1.1, a fix, although `STABILITY.md` counts a change in what the decision
answers as breaking: that rule is read here as being about the documented answer. The spans at which .NET's answer
moves are longer than any call waits; the Fable ones raised.

## D11 — A byte body is a second pair of members, not a body that is text or bytes (2026-12-07, fuaran-core#785)

**Decided.** `IHttpTransport` gains `SendBytes` and `StreamBytes`, over `HttpByteRequest`, `HttpByteResponse` and
`HttpByteStream`; `Send`, `Stream`, `HttpRequest` and `HttpResponse` are unchanged. This changes D1's "a body is text":
a body is text or bytes, chosen by the member called. A binary profile's bodies are bytes, and a caller that had only
the text members had to bring an egress of its own beside its transport.

**Considered: one body that is text or bytes** (a union in `HttpRequest.Body` and `HttpResponse.Body`). Rejected: it
changes the type of a field of both records, which breaks every caller that builds a request or reads a response,
where a new member breaks only a host that implements the seam; and the response half still needs the caller to say,
per request, which kind of body it wants back, which a member says by being called.

**The new records are written qualified** (`[<RequireQualifiedAccess>]`, `{ HttpByteRequest.Method = ... }`): they
share their labels with the text records, and an unqualified record expression must keep inferring the text record it
inferred before.

**A buffering host supplies either.** `HttpTransport.ofSendBytes` builds a whole transport over a byte send: the text
members encode a request's body as UTF-8 and read a response's body as UTF-8 text (`HttpByteResponse.toText`), which
is exact for every text, so a host that can send bytes needs nothing else. `HttpTransport.ofSend` keeps building a
transport over a text send, and its byte members raise `NotSupportedException`: bytes that are not UTF-8 have no text,
and sending a lossy reading of them would corrupt the body without a word. Considered: carrying the bytes through the
text send when they happen to be UTF-8. Rejected: the bytes would travel or fail by their content, not by the caller's
choice of transport.

**A body read as text reads the same on both hosts.** Fable decodes UTF-8 with the platform's decoder, which drops a
leading byte order mark; .NET's keeps it. `toText` skips it on .NET, so both answer what the web platform answers; a
sequence that is not UTF-8 reads as U+FFFD on both.

**In a browser** a host supplies bytes as `Uint8Array`, which is what Fable compiles `byte[]` to: `fetch` with the
`Uint8Array` as the body, `new Uint8Array(await response.arrayBuffer())` for a whole body, and for a stream
`response.body.getReader()`, whose `read()` answers `Uint8Array` chunks as they arrive. No copy and no encoding stands
between the platform and the seam.

**Version.** D2 called a new member of the interface an additive change. It is not: every host that implements the
interface stops compiling, which `STABILITY.md` counts as breaking. So this version is 0.2.0.

## D12 — A byte stream is answered at its head, read by pulling, and abandoned by the caller (2026-12-07, fuaran-core#785)

**Decided.** `StreamBytes` answers as soon as the status and headers have arrived, with `HttpByteStream`: `Next` pulls
the next chunk of the body (`None` at its end), and `Abandon` closes the response and the connection under it. It is
the shape both platforms offer: on .NET, `HttpCompletionOption.ResponseHeadersRead`, the content stream read chunk by
chunk, and the response disposed; in a browser, the reader of `response.body`, cancelled, with the request's
`AbortController` aborted.

**Why not a chunk callback, as the text stream is (D2).** A caller of a stream needs the status and headers before the
first chunk, to know what it is reading; the text stream answers them after the last. A callback also gives the
caller no say in the pace: a pull reader built on a synchronous callback must buffer what arrives faster than it is
read, and one built on an asynchronous callback needs a hand-off between two continuations on every chunk. A pull
reader is read directly, and holds no more than the chunk it answers. The text stream is unchanged for the callers
that use it.

**The library holds the reader's guarantees** (`HttpByteStream.guard`), so no caller depends on each host keeping them:
no empty chunk is answered; once the body has ended, or the stream been abandoned, `Next` answers `None` without asking
the host; a chunk the host answers after `Abandon` is dropped, and a read that fails after it answers `None`, because
the failure is the close the caller asked for; the host's `Abandon` is reached once however often, and from whatever
thread, the caller calls it.

**How it meets `Async` cancellation.** `Abandon` is a plain function and needs no token: a caller calls it when it has
read enough, from any thread. The guard links the two the other way: a computation awaiting `Next` that is cancelled
abandons the stream, so the pending read ends and the connection closes, and the computation ends as a cancelled
`Async` does. Abandoning cancels nothing of the caller's: a computation awaiting `Next` is answered `None`.

**Never retried once answered.** `HttpCall.streamBytes` retries under the policy until a response with a success
status arrives, reading a failed one whole, closing it and classifying it, and answers the stream at that head. The
call is then over: abandoning the stream, or a failure reading it, sends nothing again. The text stream's rule, never
retried once a chunk was delivered, is the same rule seen from a caller that is handed chunks rather than a reader.

## D13 — The classifier is an argument of a call, and the proved decision is stated over its answer (2026-12-07, fuaran-core#785)

**Decided.** `HttpCall.sendWith` and `HttpCall.streamWith` take the function that reads a non-success response as the
attempt's error; `send` and `stream` pass `TransportError.classify` and answer as they did. `HttpCall.sendBytes` and
`streamBytes` take one too, handed the response as its text. A 2xx is a success and never reaches the classifier. A
caller that knows a 500 carries a final outcome, or that a 429 it can read is not to be retried, answers `Permanent`
for it; one that knows a given 404 is transient answers `Transient`, with the wait it wants.

**Considered: a classifier field on `HttpCall`.** Rejected: a record holding a function loses structural equality,
and a new field breaks every construction of the record. **Considered: a function answering a retry-worthy flag.**
Rejected: the decision reads the server's retry-after and the rate-limit floor too, and the error keeps the response
for the caller; `TransportError` already says all of it.

**The model.** The decision and a run were already stated over an arbitrary failure, so every theorem about them held
for any classifier's answer; what the model did not say was what of that answer the decision reads.
`decide_reads_only_the_answer` says it: the failure's retry class, its retry-after and whether it is a 429 with none,
and nothing else. The theorems that name `classify` are about the default classifier, and the model's header now says
which are which. The differential generates the answers only a caller's classifier gives (a 5xx read as permanent, a
4xx as transient), holds the shipped decision to the new theorem as a law, and refuses a decision that re-reads the
status in place of the answer, which a corpus of the default classifier's answers could not tell from the shipped one.
The extraction does not change. `proofs.json` records the loop's use of the classifier as tested, not proved.

## D14 — The generated oracle project is not packable (2026-12-07, fuaran-core#785)

**Decided.** `Directory.Build.props` sets `IsPackable` false for `proofs/oracle/Custard.fsproj`, the way it already
holds the oracle's FSharp.Core reference: the project file is held as the prover wrote it, so the property is set from
outside. The oracle ships nothing; a tool that lists a repository's packable projects to see what a release changes
listed it as a surface with no record. A package case evaluates the property and holds it, and holds that the pack
stage writes the library's package alone.

## D15 — An internal module carries a name of this package's own (2026-12-08)

**Decided.** The internal UTF-8 helper in `Http.fs` is named `TransportUtf8`, not `Utf8`, and an internal module of the
library takes a name specific to it rather than a common one. Under Fable the package is compiled from its sources and
`internal` is not enforced, so every internal module is in scope for a consumer that opens `Fuaran.Transport`, and a
common name shadows the consumer's own module of that name: a consumer compiled under Fable whose own `Utf8.decode`
answers `string option` stopped compiling, while its .NET build, where `internal` holds, was fine. `private` cannot
hide a module that other files of the library use, and no attribute hides it from Fable. The rename changes no public
member, so it is a correction (0.2.1). `NameCollisionTests`, compiled by the .NET host and the Node runner, declares a
consumer's `Utf8` beside `open Fuaran.Transport` and fails the Fable transpile under the old name.
