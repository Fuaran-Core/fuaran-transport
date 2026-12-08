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

/// The status classes the seam reads.
module internal Status =

    /// A 2xx status.
    let isSuccess (status: int) : bool = status >= 200 && status < 300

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
    let isSuccess (response: HttpResponse) : bool = Status.isSuccess response.StatusCode

    /// The first value of the named response header (`Headers.tryFind`).
    let tryHeader (name: string) (response: HttpResponse) : string option = Headers.tryFind name response.Headers

/// UTF-8, read the same way on both hosts. Named for this package, not `Utf8`: under Fable the library compiles from its
/// sources and `internal` is not enforced, so a common name would shadow a consumer's own module of that name. A body is decoded as the web platform decodes one: a leading byte order
/// mark is dropped (Fable's decoder drops it, and .NET's keeps it, so .NET skips it here), and a sequence that is not
/// UTF-8 reads as U+FFFD.
module internal TransportUtf8 =

    let encode (text: string) : byte[] = Text.Encoding.UTF8.GetBytes text

    let decode (bytes: byte[]) : string =
#if FABLE_COMPILER
        Text.Encoding.UTF8.GetString bytes
#else
        if
            bytes.Length >= 3
            && bytes.[0] = 0xEFuy
            && bytes.[1] = 0xBBuy
            && bytes.[2] = 0xBFuy
        then
            Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
        else
            Text.Encoding.UTF8.GetString bytes
#endif

/// One outbound HTTP request whose body is bytes: `HttpRequest` with a byte body. `Body` is `None` for a request with no
/// payload. Its labels are written qualified (`HttpByteRequest.Method`), so a record of `HttpRequest`'s labels is never
/// inferred as one. Under Fable a `byte[]` is a `Uint8Array`.
[<RequireQualifiedAccess>]
type HttpByteRequest = {
    Method: string
    Url: string
    Headers: (string * string) list
    Body: byte[] option
}

/// Byte-request builders.
module HttpByteRequest =

    /// A POST carrying a byte body.
    let post (url: string) (headers: (string * string) list) (body: byte[]) : HttpByteRequest = {
        HttpByteRequest.Method = "POST"
        Url = url
        Headers = headers
        Body = Some body
    }

    /// The request with the named header set to one value (`Headers.set`).
    let withHeader (name: string) (value: string) (request: HttpByteRequest) : HttpByteRequest = {
        request with
            Headers = Headers.set name value request.Headers
    }

    /// A text request as bytes: its body encoded as UTF-8, everything else as it is.
    let ofText (request: HttpRequest) : HttpByteRequest = {
        HttpByteRequest.Method = request.Method
        Url = request.Url
        Headers = request.Headers
        Body = request.Body |> Option.map TransportUtf8.encode
    }

/// One HTTP response whose body is bytes: `HttpResponse` with the body's bytes as they arrived. Its labels are written
/// qualified (`HttpByteResponse.StatusCode`).
[<RequireQualifiedAccess>]
type HttpByteResponse = {
    StatusCode: int
    Headers: (string * string) list
    Body: byte[]
}

/// Byte-response readers.
module HttpByteResponse =

    /// A 2xx status.
    let isSuccess (response: HttpByteResponse) : bool = Status.isSuccess response.StatusCode

    /// The response with its body read as UTF-8 text, as the web platform decodes a body: a leading byte order mark
    /// dropped, and a sequence that is not UTF-8 read as U+FFFD. The same on both hosts.
    let toText (response: HttpByteResponse) : HttpResponse = {
        StatusCode = response.StatusCode
        Headers = response.Headers
        Body = TransportUtf8.decode response.Body
    }

/// A response whose body is read as it arrives: its status and headers, answered once they have arrived, and a reader
/// that pulls the body chunk by chunk. Its labels are written qualified (`HttpByteStream.Next`).
///
/// `Next` answers the next chunk of the body as it arrives, or `None` at its end; a failure to read (the body cut off
/// part way) is raised as an exception. `Abandon` stops the response: the host closes it and the connection under it,
/// and any `Next` pending or after it answers `None`. It may be called at any time, from any thread, more than once.
[<RequireQualifiedAccess>]
type HttpByteStream = {
    StatusCode: int
    Headers: (string * string) list
    Next: unit -> Async<byte[] option>
    Abandon: unit -> unit
}

/// The reader's guarantees, held by the library rather than trusted to each host.
module HttpByteStream =

    /// A function that runs `f` the first time it is called and does nothing after: at most once, though calls race.
    let private once (f: unit -> unit) : unit -> unit =
        let ran = ref 0

        fun () ->
#if FABLE_COMPILER
            let first = ran.Value = 0
            ran.Value <- 1
#else
            let first = Threading.Interlocked.Exchange(&ran.contents, 1) = 0
#endif
            if first then
                f ()

    /// The stream with its reader's guarantees held whatever the host does: `Next` never answers an empty chunk, and
    /// once the body has ended it answers `None` without asking the host again; `Abandon` reaches the host's at most
    /// once, after which `Next` answers `None` without asking the host, a chunk the host answers after it is dropped,
    /// and a read that fails after it answers `None`, the failure being the close the caller asked for. A computation
    /// awaiting `Next` that is cancelled abandons the stream, so the pending read ends and the connection closes; the
    /// computation itself ends as a cancelled `Async` does.
    let guard (stream: HttpByteStream) : HttpByteStream =
        let abandoned = ref false
        let ended = ref false
        let closeHost = once stream.Abandon

        let abandon () =
            abandoned.Value <- true
            closeHost ()

        let rec pull () : Async<byte[] option> = async {
            if abandoned.Value || ended.Value then
                return None
            else
                let! read = async {
                    try
                        let! chunk = stream.Next()
                        return Ok chunk
                    with ex ->
                        return Error ex
                }

                match read with
                | _ when abandoned.Value -> return None
                | Error ex -> return raise ex
                | Ok None ->
                    ended.Value <- true
                    return None
                | Ok(Some chunk) when chunk.Length = 0 -> return! pull ()
                | Ok(Some chunk) -> return Some chunk
        }

        let next () = async {
            let! token = Async.CancellationToken
            let registration = token.Register(fun () -> abandon ())

            try
                return! pull ()
            finally
#if !FABLE_COMPILER
                // A long-lived token keeps every registration until it is disposed; Fable's has no Dispose.
                registration.Dispose()
#endif
                ()
        }

        {
            HttpByteStream.StatusCode = stream.StatusCode
            Headers = stream.Headers
            Next = next
            Abandon = abandon
        }

    /// A stream over a body already read whole: it answers the body as one chunk, then its end.
    let internal ofResponse (response: HttpByteResponse) : HttpByteStream =
        let pending = ref (Some response.Body)

        guard {
            HttpByteStream.StatusCode = response.StatusCode
            Headers = response.Headers
            Next =
                fun () -> async {
                    let chunk = pending.Value
                    pending.Value <- None
                    return chunk
                }
            Abandon = fun () -> pending.Value <- None
        }

    /// The rest of the body, read to its end and joined.
    let internal readToEnd (stream: HttpByteStream) : Async<byte[]> =
        let rec go (pieces: byte[] list) = async {
            let! chunk = stream.Next()

            match chunk with
            | Some bytes -> return! go (bytes :: pieces)
            | None -> return Array.concat (List.rev pieces)
        }

        go []

/// The egress a host supplies. Four methods, one async boundary each; the library never sees a concrete HTTP client.
///
/// `Send` answers the whole response. `Stream` answers the status and headers once the body is done, and delivers a
/// success body to `onChunk` as it arrives, in order, each chunk once; the answer's `Body` is then empty. A non-success
/// body is read whole into the answer and `onChunk` is not called. `SendBytes` is `Send` with bytes for both bodies.
/// `StreamBytes` answers as soon as the status and headers have arrived, with a reader that pulls the body as it
/// arrives and a way to abandon it (`HttpByteStream`). A transport failure (no response, or a body cut off part way)
/// is raised as an exception; the retry loop reads it as `TransportError.Network`.
///
/// On .NET a host implements the byte members over `HttpClient`: `ByteArrayContent` and `ReadAsByteArrayAsync`, and,
/// for `StreamBytes`, `HttpCompletionOption.ResponseHeadersRead` with the content stream read chunk by chunk and the
/// response disposed to abandon. In a browser they are `fetch` with a `Uint8Array` body: `arrayBuffer()` for the whole
/// body, and for a stream `response.body.getReader()`, whose `read()` answers `Uint8Array` chunks, with `cancel()`
/// on the reader and `abort()` on the request's `AbortController` to abandon.
type IHttpTransport =
    abstract member Send: request: HttpRequest -> Async<HttpResponse>
    abstract member Stream: request: HttpRequest * onChunk: (string -> unit) -> Async<HttpResponse>
    abstract member SendBytes: request: HttpByteRequest -> Async<HttpByteResponse>
    abstract member StreamBytes: request: HttpByteRequest -> Async<HttpByteStream>

/// Transport constructors, for a host whose client buffers a whole body, and for tests.
module HttpTransport =

    /// A whole response answered as a stream answers it: a non-empty success body goes to `onChunk` as one chunk and
    /// the answer's body is emptied; a non-success response is answered whole.
    let private streamed (onChunk: string -> unit) (response: HttpResponse) : HttpResponse =
        if HttpResponse.isSuccess response then
            if response.Body <> "" then
                onChunk response.Body

            { response with Body = "" }
        else
            response

    /// A transport over a host's buffering text send. `Stream` sends, then delivers a non-empty success body to
    /// `onChunk` as one chunk and answers the response with its body emptied. It carries no byte body: `SendBytes` and
    /// `StreamBytes` raise `NotSupportedException`, because bytes that are not UTF-8 have no text to send. A host
    /// whose client can send bytes builds its transport with `ofSendBytes`, which carries both.
    let ofSend (send: HttpRequest -> Async<HttpResponse>) : IHttpTransport =
        let textOnly () =
            NotSupportedException
                "this transport carries text bodies only: build it with HttpTransport.ofSendBytes to carry bytes"

        { new IHttpTransport with
            member _.Send request = send request

            member _.Stream(request, onChunk) = async {
                let! response = send request
                return streamed onChunk response
            }

            member _.SendBytes _ = async { return raise (textOnly ()) }
            member _.StreamBytes _ = async { return raise (textOnly ()) }
        }

    /// A transport over a host's buffering byte send, carrying both kinds of body. `SendBytes` is the send. `Send`
    /// sends the text request's body as its UTF-8 bytes and reads the response's body as UTF-8 text
    /// (`HttpByteResponse.toText`). `Stream` sends, then delivers a non-empty success body to `onChunk` as one chunk of
    /// that text and answers the response with its body emptied. `StreamBytes` sends, then answers the response with
    /// its body as one chunk.
    let ofSendBytes (send: HttpByteRequest -> Async<HttpByteResponse>) : IHttpTransport =
        { new IHttpTransport with
            member _.Send request = async {
                let! response = send (HttpByteRequest.ofText request)
                return HttpByteResponse.toText response
            }

            member _.Stream(request, onChunk) = async {
                let! response = send (HttpByteRequest.ofText request)
                return streamed onChunk (HttpByteResponse.toText response)
            }

            member _.SendBytes request = send request

            member _.StreamBytes request = async {
                let! response = send request
                return HttpByteStream.ofResponse response
            }
        }
