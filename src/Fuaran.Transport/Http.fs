// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Transport

open System

/// Header lists, read the way HTTP reads them: a header name matches case-insensitively.
module Headers =

    /// Whether two header names are the same header.
    let sameName (a: string) (b: string) : bool =
        String.Equals(a, b, StringComparison.OrdinalIgnoreCase)

    /// The first value of the named header, when the list carries one.
    let tryFind (name: string) (headers: (string * string) list) : string option =
        headers |> List.tryFind (fun (key, _) -> sameName key name) |> Option.map snd

    /// The list with the named header set to one value: every header of that name is replaced, the rest kept in order.
    let set (name: string) (value: string) (headers: (string * string) list) : (string * string) list =
        (headers |> List.filter (fun (key, _) -> not (sameName key name)))
        @ [ name, value ]

/// One outbound HTTP request, host-agnostic. `Url` is whatever the transport resolves: an absolute address, or a path
/// against a base address the host configured. `Headers` are the request's own headers; `Body` is `None` for a request
/// with no payload and `Some text` otherwise. The records carry FSharp.Core and primitive types only, so the same
/// source compiles for a .NET host and a Fable host.
type HttpRequest = {
    Method: string
    Url: string
    Headers: (string * string) list
    Body: string option
}

/// Request builders.
module HttpRequest =

    /// A POST carrying a body.
    let post (url: string) (headers: (string * string) list) (body: string) : HttpRequest = {
        Method = "POST"
        Url = url
        Headers = headers
        Body = Some body
    }

    /// A GET, which carries no body.
    let get (url: string) (headers: (string * string) list) : HttpRequest = {
        Method = "GET"
        Url = url
        Headers = headers
        Body = None
    }

    /// The request with the named header set to one value (`Headers.set`).
    let withHeader (name: string) (value: string) (request: HttpRequest) : HttpRequest = {
        request with
            Headers = Headers.set name value request.Headers
    }

/// One HTTP response, host-agnostic. `Headers` are the response's headers, every one the host received: a transport
/// that drops them takes the server's retry-after and every other header away from the caller. `Body` is the body as
/// text; for a response delivered by `IHttpTransport.Stream` with a success status it is empty, because the body went
/// to the chunk callback.
type HttpResponse = {
    StatusCode: int
    Headers: (string * string) list
    Body: string
}

/// Response readers.
module HttpResponse =

    /// A 2xx status.
    let isSuccess (response: HttpResponse) : bool =
        response.StatusCode >= 200 && response.StatusCode < 300

    /// The first value of the named response header (`Headers.tryFind`).
    let tryHeader (name: string) (response: HttpResponse) : string option = Headers.tryFind name response.Headers

/// The egress a host supplies. Two methods, one async boundary each; the library never sees a concrete HTTP client.
///
/// `Send` answers the whole response. `Stream` answers the status and headers once the body is done, and delivers a
/// success body to `onChunk` as it arrives, in order, each chunk once; the answer's `Body` is then empty. A non-success
/// body is read whole into the answer and `onChunk` is not called. A transport failure (no response, or a body cut off
/// part way) is raised as an exception; the retry loop reads it as `TransportError.Network`.
type IHttpTransport =
    abstract member Send: request: HttpRequest -> Async<HttpResponse>
    abstract member Stream: request: HttpRequest * onChunk: (string -> unit) -> Async<HttpResponse>

/// Transport constructors.
module HttpTransport =

    /// A transport over a host's buffering send. `Stream` sends, then delivers a non-empty success body to `onChunk` as
    /// one chunk and answers the response with its body emptied. For a host that cannot read a body incrementally, and
    /// for tests.
    let ofSend (send: HttpRequest -> Async<HttpResponse>) : IHttpTransport =
        { new IHttpTransport with
            member _.Send request = send request

            member _.Stream(request, onChunk) = async {
                let! response = send request

                if HttpResponse.isSuccess response then
                    if response.Body <> "" then
                        onChunk response.Body

                    return { response with Body = "" }
                else
                    return response
            }
        }
