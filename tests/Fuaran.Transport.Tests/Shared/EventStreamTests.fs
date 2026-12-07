// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The event-stream parser: the standard's worked examples, its line-ending and field rules, and the law that the
/// events a stream yields do not depend on where the chunk boundaries fall.
module Fuaran.Transport.Tests.EventStreamTests

open Fuaran.Transport
open Fuaran.Transport.Tests.Check

/// Feed the chunks in order and answer every event.
let private parse (chunks: string list) : ServerEvent list =
    chunks
    |> List.fold
        (fun (state, events) chunk ->
            let next, fresh = EventStream.feed state chunk
            next, events @ fresh)
        (EventStream.initial, [])
    |> snd

let private message (data: string) (id: string) = {
    EventType = "message"
    Data = data
    LastEventId = id
}

/// Every way of cutting the text into two chunks, and into one-character chunks.
let private chunkings (text: string) : string list list = [
    yield [ text ]
    for cut in 0 .. text.Length do
        yield [ text.Substring(0, cut); text.Substring cut ]
    yield [ for c in text -> string c ]
]

let private streams = [
    "data: YHOO\ndata: +2\ndata: 10\n\n"
    ": test stream\n\ndata: first event\nid: 1\n\ndata:second event\nid\n\ndata:  third event\n"
    "data\n\ndata\ndata\n\ndata:"
    "event: add\r\ndata: 73857293\r\n\r\nevent: remove\rdata: 2153\r\rdata: x\n\n"
    "﻿data: a\r\n\r\ndata: b\r\r\n"
]

let cases: Case list = [
    case "data lines are joined by line feeds"
    <| fun expect ->
        equal expect "events" [ message "YHOO\n+2\n10" "" ] (parse [ "data: YHOO\ndata: +2\ndata: 10\n\n" ])

    case "comments are skipped, ids persist, an unfinished event is discarded"
    <| fun expect ->
        equal
            expect
            "events"
            [ message "first event" "1"; message "second event" "" ]
            (parse [
                ": test stream\n\ndata: first event\nid: 1\n\ndata:second event\nid\n\ndata:  third event\n"
            ])

    case "an empty data line dispatches an empty event, and a blank line with no data dispatches nothing"
    <| fun expect -> equal expect "events" [ message "" ""; message "\n" "" ] (parse [ "data\n\ndata\ndata\n\ndata:" ])

    case "one leading space is removed from a value, and only one"
    <| fun expect ->
        equal expect "events" [ message "test" ""; message " test" "" ] (parse [ "data:test\n\ndata:  test\n\n" ])

    case "the event type is read, reset after each event, and defaults to message"
    <| fun expect ->
        equal
            expect
            "events"
            [
                {
                    EventType = "add"
                    Data = "73857293"
                    LastEventId = ""
                }
                message "next" ""
            ]
            (parse [ "event: add\ndata: 73857293\n\ndata: next\n\n" ])

    case "CR LF, LF and CR each end a line"
    <| fun expect ->
        equal
            expect
            "events"
            [ message "a" ""; message "b" ""; message "c" "" ]
            (parse [ "data: a\r\n\r\ndata: b\n\ndata: c\r\r" ])

    case "a CR at the end of one chunk and an LF opening the next are one line break"
    <| fun expect ->
        equal expect "events" [ message "a" "" ] (parse [ "data: a\r"; "\n\r"; "\n" ])
        equal expect "no blank line between them" [ message "a\nb" "" ] (parse [ "data: a\r"; "\ndata: b\r\n"; "\r\n" ])

    case "a leading byte order mark is skipped, and one anywhere else is data"
    <| fun expect ->
        equal expect "leading" [ message "a" "" ] (parse [ "﻿"; "data: a\n\n" ])
        equal expect "inside" [ message "﻿a" "" ] (parse [ "data: ﻿a\n\n" ])

    case "an id holding U+0000 is ignored, and other fields, retry among them, are ignored"
    <| fun expect ->
        equal
            expect
            "events"
            [ message "x" "7"; message "y" "7" ]
            (parse [ "id: 7\ndata: x\n\nid: 8\u00009\nretry: 1000\nfoo: bar\ndata: y\n\n" ])

    case "the events do not depend on where the chunk boundaries fall"
    <| fun expect ->
        for text in streams do
            let whole = parse [ text ]

            for chunks in chunkings text do
                equal expect (sprintf "%A" chunks) whole (parse chunks)

    case "a reader hands each completed event to its callback"
    <| fun expect ->
        let seen = ResizeArray<ServerEvent>()
        let read = EventStream.reader seen.Add
        read "data: one\n"
        equal expect "nothing before the blank line" 0 seen.Count
        read "\ndata: two\n\n"
        equal expect "events" [ message "one" ""; message "two" "" ] (List.ofSeq seen)
]
