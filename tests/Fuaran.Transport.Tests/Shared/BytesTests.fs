// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Byte bodies each way, byte chunks on a stream, abandoning a stream, and the classifier a call takes: one named case
/// per rule, against the virtual sleeper and scripted hosts. No case waits on a real clock.
module Fuaran.Transport.Tests.BytesTests

open System
open System.Threading
open Fuaran.Transport
open Fuaran.Transport.Tests.Check
open Fuaran.Transport.Tests.Virtual

let private ms (n: float) = TimeSpan.FromMilliseconds n

let private policy: RetryPolicy = {
    MaxAttempts = 4
    InitialBackoff = ms 100.0
    MaxBackoff = ms 1000.0
    RateLimitFloor = None
}

let private bytes (values: int list) : byte[] = values |> List.map byte |> Array.ofList

/// Bytes that are not UTF-8: a lone continuation byte, a zero and a byte no UTF-8 sequence holds.
let private binary = bytes [ 0x80; 0x00; 0xFF; 0x41 ]

let private byteResponse (status: int) (headers: (string * string) list) (body: byte[]) : HttpByteResponse = {
    HttpByteResponse.StatusCode = status
    Headers = headers
    Body = body
}

/// A buffering byte host that answers from a script and records every request it was sent.
type private ByteHost(script: HttpByteResponse list) =
    let mutable remaining = script
    let requests = ResizeArray<HttpByteRequest>()

    member _.Requests = List.ofSeq requests

    member _.Send(request: HttpByteRequest) : Async<HttpByteResponse> = async {
        requests.Add request

        match remaining with
        | response :: rest ->
            remaining <- rest
            return response
        | [] -> return failwith "the script has no response for this request"
    }

/// What one attempt at a byte stream does.
type private Opening =
    /// Answer this status and these headers, then these chunks, then the end.
    | Opens of status: int * headers: (string * string) list * chunks: byte[] list
    /// Answer a success status, deliver these chunks, then raise, as a body cut off part way does.
    | CutsOff of chunks: byte[] list * message: string
    /// Raise before any head, as a refused connection does.
    | Refuses of message: string

/// A streaming byte host that plays a script, one opening per request, and counts what the reader asked of it.
type private StreamHost(script: Opening list) =
    let mutable remaining = script
    let requests = ResizeArray<HttpByteRequest>()
    let mutable reads = 0
    let mutable abandons = 0

    /// Run inside each read, before it answers: lets a case act while a read is pending.
    member val DuringRead: unit -> unit = ignore with get, set

    member _.Requests = List.ofSeq requests
    member _.Reads = reads
    member _.Abandons = abandons

    member this.Open(request: HttpByteRequest) : Async<HttpByteStream> = async {
        requests.Add request

        let step =
            match remaining with
            | step :: rest ->
                remaining <- rest
                step
            | [] -> failwith "the script has no opening for this request"

        let status, headers, chunks, cut =
            match step with
            | Opens(status, headers, chunks) -> status, headers, chunks, None
            | CutsOff(chunks, message) -> 200, [], chunks, Some message
            | Refuses message -> failwith message

        let pending = ref chunks

        return {
            HttpByteStream.StatusCode = status
            Headers = headers
            Next =
                fun () -> async {
                    reads <- reads + 1
                    this.DuringRead()

                    match pending.Value, cut with
                    | chunk :: rest, _ ->
                        pending.Value <- rest
                        return Some chunk
                    | [], Some message -> return failwith message
                    | [], None -> return None
                }
            Abandon = fun () -> abandons <- abandons + 1
        }
    }

    interface IHttpTransport with
        member _.Send _ = async { return failwith "the stream host streams bytes only" }

        member _.Stream(_, _) = async { return failwith "the stream host streams bytes only" }

        member _.SendBytes _ = async { return failwith "the stream host streams bytes only" }

        member this.StreamBytes request = this.Open request

let private byteCall: HttpByteCall =
    HttpByteCall.ofRequest (HttpByteRequest.post "/v1/blobs" [ "Content-Type", "application/cbor" ] binary)

let private openScripted (script: Opening list) : VirtualHost * StreamHost * Result<HttpByteStream, RetryFailure> =
    let host = VirtualHost(JitterDraw = 1.0)
    let streams = StreamHost script

    let result =
        runNow (HttpCall.streamBytes TransportError.classify host.Host policy streams byteCall)

    host, streams, result

/// The whole body, read to its end, each chunk as a list.
let private readAll (stream: HttpByteStream) : int list list =
    let rec go acc =
        match runNow (stream.Next()) with
        | Some chunk -> go ([ for b in chunk -> int b ] :: acc)
        | None -> List.rev acc

    go []

let private opened (result: Result<HttpByteStream, RetryFailure>) : HttpByteStream =
    match result with
    | Ok stream -> stream
    | Error failure -> failwithf "the stream did not open: %A" failure

let private listOf (chunk: byte[] option) : int list option =
    chunk |> Option.map (fun bytes -> [ for b in bytes -> int b ])

let private unavailable = response 503 [] "busy"

let private textCall: HttpCall =
    HttpCall.ofRequest (HttpRequest.post "/v1/things" [] "{}")

let private reason (result: Result<'T, RetryFailure>) : StopReason option =
    match result with
    | Error failure -> Some failure.Reason
    | Ok _ -> None

let cases: Case list = [
    // ── t2: a byte body, each way ────────────────────────────────────────────────────────────────────────────────
    case "a byte request is sent, and a byte response read, through the seam, every byte as it is"
    <| fun expect ->
        let host =
            ByteHost [ byteResponse 200 [ "Content-Type", "application/cbor" ] binary ]

        let transport = HttpTransport.ofSendBytes host.Send

        let answered =
            runNow (transport.SendBytes(HttpByteRequest.post "/v1/blobs" [] binary))

        equal expect "the body the host received" [ Some(List.ofArray binary) ] [
            for r in host.Requests -> r.Body |> Option.map List.ofArray
        ]

        equal expect "the body answered" (List.ofArray binary) (List.ofArray answered.Body)
        equal expect "status" 200 answered.StatusCode

    case "a byte transport carries a text request as its UTF-8 bytes and reads a text response from them"
    <| fun expect ->
        let text = "café € \U0001F600"

        let utf8 =
            bytes [
                0x63
                0x61
                0x66
                0xC3
                0xA9
                0x20
                0xE2
                0x82
                0xAC
                0x20
                0xF0
                0x9F
                0x98
                0x80
            ]

        let host = ByteHost [ byteResponse 201 [ "X-Id", "7" ] utf8 ]
        let transport = HttpTransport.ofSendBytes host.Send

        let answered =
            runNow (transport.Send(HttpRequest.post "/v1/things" [ "A", "b" ] text))

        equal expect "the bytes sent" [ Some(List.ofArray utf8) ] [
            for r in host.Requests -> r.Body |> Option.map List.ofArray
        ]

        equal expect "the request's other parts" [ "POST", "/v1/things", [ "A", "b" ] ] [
            for r in host.Requests -> r.Method, r.Url, r.Headers
        ]

        equal expect "the text answered" (response 201 [ "X-Id", "7" ] text) answered

    case "a byte transport's text stream delivers a success body as one chunk and answers a failure's body whole"
    <| fun expect ->
        let host =
            ByteHost [
                byteResponse 200 [] (bytes [ 0x68; 0x69 ])
                byteResponse 500 [] (bytes [ 0x6E; 0x6F ])
            ]

        let transport = HttpTransport.ofSendBytes host.Send
        let chunks = ResizeArray<string>()
        let first = runNow (transport.Stream(HttpRequest.get "/a" [], chunks.Add))
        let second = runNow (transport.Stream(HttpRequest.get "/b" [], chunks.Add))
        equal expect "chunks" [ "hi" ] (List.ofSeq chunks)
        equal expect "the success, its body emptied" (response 200 [] "") first
        equal expect "the failure, whole" (response 500 [] "no") second
        equal expect "a GET carries no body" [ None; None ] [ for r in host.Requests -> r.Body ]

    case "a byte response read as text drops a leading byte order mark and reads what is not UTF-8 as U+FFFD"
    <| fun expect ->
        let marked = byteResponse 200 [] (bytes [ 0xEF; 0xBB; 0xBF; 0x6F; 0x6B ])
        equal expect "the mark is dropped" "ok" (HttpByteResponse.toText marked).Body
        let broken = byteResponse 200 [] (bytes [ 0x61; 0xFF; 0x62 ])
        equal expect "a byte that is not UTF-8" "a�b" (HttpByteResponse.toText broken).Body

    case "a text transport carries no byte body: its byte members raise NotSupportedException"
    <| fun expect ->
        let transport = HttpTransport.ofSend (fun _ -> async { return response 200 [] "x" })

        let raised (computation: Async<'T>) =
            try
                runNow computation |> ignore
                None
            with ex ->
                Some ex

        for name, outcome in
            [
                "SendBytes", raised (transport.SendBytes(HttpByteRequest.post "/x" [] binary))
                "StreamBytes", raised (transport.StreamBytes(HttpByteRequest.post "/x" [] binary))
            ] do
            expect
                $"{name} raised NotSupportedException"
                (outcome |> Option.exists (fun ex -> ex :? NotSupportedException))

    case "a byte call is retried under the policy, with its idempotency key on every attempt"
    <| fun expect ->
        let host =
            ByteHost [ byteResponse 503 [] [||]; byteResponse 200 [] (bytes [ 1; 2 ]) ]

        let virtualHost = VirtualHost(JitterDraw = 1.0)

        let keyed = {
            byteCall with
                IdempotencyKey = Some "key-9"
        }

        let result =
            runNow (
                HttpCall.sendBytes
                    TransportError.classify
                    virtualHost.Host
                    policy
                    (HttpTransport.ofSendBytes host.Send)
                    keyed
            )

        equal expect "answered" (Ok [ 1; 2 ]) (result |> Result.map (fun r -> List.ofArray r.Body |> List.map int))
        equal expect "waits" [ ms 100.0 ] virtualHost.Waits

        equal expect "the key on every attempt" [ Some "key-9"; Some "key-9" ] [
            for r in host.Requests -> Headers.tryFind HttpCall.IdempotencyKeyHeader r.Headers
        ]

    // ── t3: byte chunks on a stream ──────────────────────────────────────────────────────────────────────────────
    case "a streamed response is answered at its head, and delivers its byte chunks as they arrive, in order, once"
    <| fun expect ->
        let _, streams, result =
            openScripted [
                Opens(200, [ "Content-Type", "application/json-seq" ], [ bytes [ 1; 2 ]; bytes [ 3 ] ])
            ]

        let stream = opened result
        equal expect "nothing read before the caller asks" 0 streams.Reads
        equal expect "headers" [ "Content-Type", "application/json-seq" ] stream.Headers
        equal expect "chunks" [ [ 1; 2 ]; [ 3 ] ] (readAll stream)
        let readsAtEnd = streams.Reads
        equal expect "after the end" None (runNow (stream.Next()))
        equal expect "the end is not asked for again" readsAtEnd streams.Reads

    case "an empty chunk from the host is never delivered"
    <| fun expect ->
        let _, _, result =
            openScripted [ Opens(200, [], [ [||]; bytes [ 7 ]; [||]; [||]; bytes [ 8 ] ]) ]

        equal expect "chunks" [ [ 7 ]; [ 8 ] ] (readAll (opened result))

    case "a byte transport over a buffering send streams the whole body as one chunk"
    <| fun expect ->
        let host = ByteHost [ byteResponse 200 [] binary ]

        let stream =
            runNow ((HttpTransport.ofSendBytes host.Send).StreamBytes(byteCall.Request))

        equal expect "chunks" [ [ for b in binary -> int b ] ] (readAll stream)

    case "a stream whose head is not a success is read whole, closed, classified and retried"
    <| fun expect ->
        let virtualHost, streams, result =
            openScripted [
                Opens(503, [ "Retry-After", "2" ], [ bytes [ 0x62 ]; bytes [ 0x75; 0x73; 0x79 ] ])
                Opens(200, [], [ bytes [ 5 ] ])
            ]

        equal expect "chunks of the success" [ [ 5 ] ] (readAll (opened result))
        equal expect "the server's wait" [ TimeSpan.FromSeconds 2.0 ] virtualHost.Waits
        equal expect "the failed stream was closed" 1 streams.Abandons
        equal expect "attempts" 2 streams.Requests.Length

    case "a stream that never opens is retried; a permanent failure answers its body as text"
    <| fun expect ->
        let _, streams, result =
            openScripted [ Refuses "refused"; Opens(404, [], [ bytes [ 0x67; 0x6F; 0x6E; 0x65 ] ]) ]

        match result with
        | Error failure ->
            equal expect "reason" StopReason.NotRetryable failure.Reason
            equal expect "attempts" 2 failure.Attempts
            equal expect "the error" (Some(TransportError.Permanent(response 404 [] "gone"))) failure.LastError
        | Ok _ -> expect "a 404 opened as a stream" false

        equal expect "requests" 2 streams.Requests.Length

    // ── t4: a stream can be abandoned ────────────────────────────────────────────────────────────────────────────
    case "an abandoned stream delivers no further chunk, and closes the response once"
    <| fun expect ->
        let _, streams, result =
            openScripted [ Opens(200, [], [ bytes [ 1 ]; bytes [ 2 ]; bytes [ 3 ] ]) ]

        let stream = opened result
        equal expect "the first chunk" (Some [ 1 ]) (listOf (runNow (stream.Next())))
        stream.Abandon()
        stream.Abandon()
        equal expect "after abandoning" None (listOf (runNow (stream.Next())))
        equal expect "and again" None (listOf (runNow (stream.Next())))
        equal expect "the host closed the response once" 1 streams.Abandons
        equal expect "the host was not read after it" 1 streams.Reads

    case "an abandoned stream is not retried"
    <| fun expect ->
        let virtualHost, streams, result =
            openScripted [
                Opens(503, [], [])
                Opens(200, [], [ bytes [ 1 ]; bytes [ 2 ] ])
                Opens(200, [], [])
            ]

        let stream = opened result
        equal expect "the first chunk" (Some [ 1 ]) (listOf (runNow (stream.Next())))
        stream.Abandon()

        for _ in 1..3 do
            equal expect "after abandoning" None (listOf (runNow (stream.Next())))

        equal expect "requests: the failure and the stream, and none after it" 2 streams.Requests.Length
        equal expect "one wait, before the stream opened" [ ms 100.0 ] virtualHost.Waits

    case "a chunk the host answers after the stream was abandoned is dropped"
    <| fun expect ->
        let _, streams, result =
            openScripted [ Opens(200, [], [ bytes [ 1 ]; bytes [ 2 ] ]) ]

        let stream = opened result
        streams.DuringRead <- fun () -> stream.Abandon()
        equal expect "the read pending as the stream was abandoned" None (listOf (runNow (stream.Next())))
        equal expect "closed once" 1 streams.Abandons

    case "a read that fails after the stream was abandoned answers the end, not the failure"
    <| fun expect ->
        let _, streams, result = openScripted [ CutsOff([], "disposed") ]
        let stream = opened result
        streams.DuringRead <- fun () -> stream.Abandon()
        equal expect "the end" None (listOf (runNow (stream.Next())))

    case "a read that fails before any abandonment is raised to the caller, and the call is not sent again"
    <| fun expect ->
        let _, streams, result =
            openScripted [ CutsOff([ bytes [ 4 ] ], "reset"); Opens(200, [], []) ]

        let stream = opened result
        equal expect "the chunk before the cut" (Some [ 4 ]) (listOf (runNow (stream.Next())))

        let failed =
            try
                runNow (stream.Next()) |> ignore
                None
            with ex ->
                Some ex.Message

        equal expect "the failure" (Some "reset") failed
        equal expect "requests" 1 streams.Requests.Length

    case "cancelling the computation awaiting a chunk abandons the stream"
    <| fun expect ->
        let continuation: (byte[] option -> unit) option ref = ref None

        let pending: HttpByteStream = {
            HttpByteStream.StatusCode = 200
            Headers = []
            Next = fun () -> Async.FromContinuations(fun (resume, _, _) -> continuation.Value <- Some resume)
            Abandon =
                fun () ->
                    // A host's pending read ends when its response is closed; this one ends with a late chunk.
                    match continuation.Value with
                    | Some resume ->
                        continuation.Value <- None
                        resume (Some(bytes [ 9 ]))
                    | None -> ()
        }

        let stream = HttpByteStream.guard pending
        let source = new CancellationTokenSource()
        let outcome = ref "pending"

        Async.StartWithContinuations(
            stream.Next(),
            (fun chunk -> outcome.Value <- sprintf "answered %A" (listOf chunk)),
            (fun ex -> outcome.Value <- "raised " + ex.Message),
            (fun _ -> outcome.Value <- "cancelled"),
            source.Token
        )

        equal expect "the read is pending" "pending" outcome.Value
        source.Cancel()
        expect "the pending read was ended by the close" continuation.Value.IsNone

        // On .NET the resumed computation may finish on another thread, after this line; it never answers the chunk.
        expect
            $"the computation answered no chunk ({outcome.Value})"
            (List.contains outcome.Value [ "pending"; "cancelled"; "answered None" ])

        equal expect "after it" None (listOf (runNow (stream.Next())))

    // ── t5: a classifier on send ─────────────────────────────────────────────────────────────────────────────────
    case "a classifier that reads a 503 as permanent stops the call at once"
    <| fun expect ->
        let host = VirtualHost(JitterDraw = 1.0)

        let transport =
            ScriptedTransport(host, [ Respond unavailable; Respond(response 200 [] "x") ], TimeSpan.Zero)

        let known (r: HttpResponse) = TransportError.Permanent r
        let result = runNow (HttpCall.sendWith known host.Host policy transport textCall)
        equal expect "reason" (Some StopReason.NotRetryable) (reason result)
        equal expect "attempts" 1 transport.Requests.Length

    case "a classifier that reads a 404 as transient retries it, with the wait it names"
    <| fun expect ->
        let host = VirtualHost(JitterDraw = 1.0)
        let ok = response 200 [] "x"

        let transport =
            ScriptedTransport(host, [ Respond(response 404 [] "not yet"); Respond ok ], TimeSpan.Zero)

        let eventually (r: HttpResponse) =
            TransportError.Transient(r, Some(TimeSpan.FromSeconds 3.0))

        let result =
            runNow (HttpCall.sendWith eventually host.Host policy transport textCall)

        equal expect "answered" (Ok ok) result
        equal expect "the classifier's wait" [ TimeSpan.FromSeconds 3.0 ] host.Waits

    case "a classifier is handed each non-success response, and never a success"
    <| fun expect ->
        let host = VirtualHost(JitterDraw = 1.0)
        let ok = response 204 [] ""

        let transport =
            ScriptedTransport(host, [ Respond unavailable; Respond(response 429 [] ""); Respond ok ], TimeSpan.Zero)

        let handed = ResizeArray<int>()

        let recording (r: HttpResponse) =
            handed.Add r.StatusCode
            TransportError.classify r

        let result =
            runNow (HttpCall.sendWith recording host.Host policy transport textCall)

        equal expect "answered" (Ok ok) result
        equal expect "handed" [ 503; 429 ] (List.ofSeq handed)

    case "the stream takes the classifier too, and the default classifier is TransportError.classify"
    <| fun expect ->
        let run (stream: VirtualHost -> ScriptedTransport -> Async<Result<HttpResponse, RetryFailure>>) =
            let host = VirtualHost(JitterDraw = 1.0)

            let transport =
                ScriptedTransport(host, [ Respond unavailable; Respond(response 200 [] "x") ], TimeSpan.Zero)

            let result = runNow (stream host transport)
            reason result, transport.Requests.Length

        let known (r: HttpResponse) = TransportError.Permanent r

        equal
            expect
            "a classifier that stops a 503"
            (Some StopReason.NotRetryable, 1)
            (run (fun host transport -> HttpCall.streamWith known host.Host policy transport textCall ignore))

        equal
            expect
            "the default retries it"
            (None, 2)
            (run (fun host transport -> HttpCall.stream host.Host policy transport textCall ignore))

    case "a byte call's classifier is handed the response as text"
    <| fun expect ->
        let host = ByteHost [ byteResponse 500 [] (bytes [ 0x6B; 0x6E; 0x6F; 0x77; 0x6E ]) ]
        let virtualHost = VirtualHost(JitterDraw = 1.0)
        let handed = ResizeArray<HttpResponse>()

        let known (r: HttpResponse) =
            handed.Add r
            TransportError.Permanent r

        let result =
            runNow (HttpCall.sendBytes known virtualHost.Host policy (HttpTransport.ofSendBytes host.Send) byteCall)

        equal expect "handed" [ response 500 [] "known" ] (List.ofSeq handed)
        equal expect "reason" (Some StopReason.NotRetryable) (reason result)
        equal expect "requests" 1 host.Requests.Length
]
