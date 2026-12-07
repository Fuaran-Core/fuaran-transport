// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The seam's types: the header reader, the classifier, and the retry-after the transport error keeps.
module Fuaran.Transport.Tests.ErrorTests

open System
open Fuaran.Transport
open Fuaran.Transport.Tests.Check
open Fuaran.Transport.Tests.Virtual

let private retryAfter (value: string) =
    TransportError.tryRetryAfter [ "Retry-After", value ]

let cases: Case list = [
    case "a header is found by name whatever its case"
    <| fun expect ->
        let headers = [ "content-type", "text/plain"; "X-Request-Id", "r-1" ]
        equal expect "lower-case lookup" (Some "r-1") (Headers.tryFind "x-request-id" headers)
        equal expect "absent" None (Headers.tryFind "Retry-After" headers)

    case "setting a header replaces every header of that name and keeps the rest in order"
    <| fun expect ->
        let headers = [ "a", "1"; "idempotency-key", "old"; "b", "2"; "Idempotency-Key", "older" ]

        equal
            expect
            "headers"
            [ "a", "1"; "b", "2"; "Idempotency-Key", "new" ]
            (Headers.set "Idempotency-Key" "new" headers)

    case "429 and every 5xx are transient, every other non-success status is permanent"
    <| fun expect ->
        for status in [ 429; 500; 502; 503; 599 ] do
            match TransportError.classify (response status [] "x") with
            | TransportError.Transient(r, None) -> equal expect $"{status} status" status r.StatusCode
            | other -> expect (sprintf "%d should be Transient, was %A" status other) false

        for status in [ 300; 400; 401; 403; 404; 409; 422 ] do
            match TransportError.classify (response status [] "x") with
            | TransportError.Permanent r -> equal expect $"{status} status" status r.StatusCode
            | other -> expect (sprintf "%d should be Permanent, was %A" status other) false

    case "the transport error keeps the server's retry-after and the response's headers"
    <| fun expect ->
        let headers = [ "retry-after", "7"; "X-RateLimit-Remaining", "0" ]

        match TransportError.classify (response 429 headers "slow down") with
        | TransportError.Transient(r, wait) ->
            equal expect "retry-after" (Some(TimeSpan.FromSeconds 7.0)) wait
            equal expect "headers reach the caller" headers r.Headers
            equal expect "body" "slow down" r.Body
        | other -> expect (sprintf "expected Transient, was %A" other) false

        let permanent = TransportError.classify (response 404 [ "X-Trace", "t" ] "gone")

        equal
            expect
            "permanent keeps its headers"
            (Some [ "X-Trace", "t" ])
            (TransportError.response permanent |> Option.map _.Headers)

    case "the refusal marker makes a response Refused, whatever its status"
    <| fun expect ->
        let refused =
            response 429 [ TransportError.RefusedHeader, "true" ] "daily quota spent"

        equal expect "refused" (TransportError.Refused "daily quota spent") (TransportError.classify refused)

    case "retry-after is read in its delta-seconds form only"
    <| fun expect ->
        equal expect "7" (Some(TimeSpan.FromSeconds 7.0)) (retryAfter "7")
        equal expect "padded" (Some(TimeSpan.FromSeconds 12.0)) (retryAfter "  12 ")
        equal expect "zero" (Some TimeSpan.Zero) (retryAfter "0")
        equal expect "negative" None (retryAfter "-1")
        equal expect "signed" None (retryAfter "+5")
        equal expect "fraction" None (retryAfter "1.5")
        equal expect "empty" None (retryAfter "")
        equal expect "http-date" None (retryAfter "Wed, 21 Oct 2026 07:28:00 GMT")
        equal expect "absent" None (TransportError.tryRetryAfter [])

        equal
            expect
            "beyond the cap"
            (Some(TimeSpan.FromSeconds(float TransportError.MaxRetryAfterSeconds)))
            (retryAfter "99999999999999999999")

    case "every transport error is in exactly one retry class"
    <| fun expect ->
        let errors = [
            TransportError.Network "reset", true
            TransportError.Transient(response 503 [] "", None), true
            TransportError.Transient(response 429 [] "", Some(TimeSpan.FromSeconds 1.0)), true
            TransportError.Permanent(response 400 [] ""), false
            TransportError.Refused "quota", false
        ]

        for error, retryable in errors do
            equal expect (TransportError.toMessage error) retryable (TransportError.isRetryable error)

    case "a buffering transport streams a success body as one chunk and an error body not at all"
    <| fun expect ->
        let reply = ref (response 200 [ "a", "1" ] "whole body")
        let transport = HttpTransport.ofSend (fun _ -> async.Return reply.Value)
        let chunks = ResizeArray<string>()
        let answered = runNow (transport.Stream(HttpRequest.get "/x" [], chunks.Add))
        equal expect "chunks" [ "whole body" ] (List.ofSeq chunks)
        equal expect "answered body" "" answered.Body
        equal expect "answered headers" [ "a", "1" ] answered.Headers
        chunks.Clear()
        reply.Value <- response 500 [] "boom"
        let failed = runNow (transport.Stream(HttpRequest.get "/x" [], chunks.Add))
        equal expect "no chunk for an error" 0 chunks.Count
        equal expect "error body kept" "boom" failed.Body
]
