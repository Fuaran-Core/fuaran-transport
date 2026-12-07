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
