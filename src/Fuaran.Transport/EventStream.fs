// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Transport

/// One event of a `text/event-stream` body: its type (`message` when the stream named none), its data (the stream's
/// `data` lines joined by line feeds) and the last event id the stream had set when the event was dispatched.
type ServerEvent = {
    EventType: string
    Data: string
    LastEventId: string
}

/// The parser's state between chunks: the unterminated tail of the text so far, and the event being built.
/// Opaque: it is threaded through `EventStream.feed`, never built or read by a caller.
type EventStreamState = private {
    /// The text after the last line break seen.
    Pending: string
    /// The text so far ended in a carriage return, so a line feed opening the next chunk belongs to that line break.
    AfterCarriageReturn: bool
    /// No character has arrived yet, so a leading byte order mark is still to be skipped.
    AtStart: bool
    /// The event type buffer.
    EventType: string
    /// The data buffer: each `data` value followed by a line feed.
    Data: string
    /// The last event id buffer, which persists from event to event.
    LastEventId: string
}

/// The one event-stream parser: pure, incremental, and fed whatever chunks the transport delivers, so no caller frames
/// an event stream for itself. It reads the stream as the HTML living standard's event-stream interpretation does:
/// a line ends at CR LF, LF or CR, wherever the chunk boundaries fall; a line opening with a colon is a comment; a
/// field's value loses one leading space; `event`, `data` and `id` are read (an `id` holding U+0000 is ignored), and
/// every other field, `retry` included, is ignored; a blank line dispatches the event, unless no `data` line arrived.
/// The text after the last line break is held, never dispatched: an event the stream did not finish is discarded.
module EventStream =

    /// The state before the first chunk.
    let initial: EventStreamState = {
        Pending = ""
        AfterCarriageReturn = false
        AtStart = true
        EventType = ""
        Data = ""
        LastEventId = ""
    }

    let private dispatch (state: EventStreamState) : EventStreamState * ServerEvent option =
        let reset = { state with EventType = ""; Data = "" }

        if state.Data = "" then
            reset, None
        else
            let event = {
                EventType = (if state.EventType = "" then "message" else state.EventType)
                Data = state.Data.Substring(0, state.Data.Length - 1)
                LastEventId = state.LastEventId
            }

            reset, Some event

    let private field (state: EventStreamState) (name: string) (value: string) : EventStreamState =
        match name with
        | "event" -> { state with EventType = value }
        | "data" -> {
            state with
                Data = state.Data + value + "\n"
          }
        | "id" when value.IndexOf '\u0000' < 0 -> { state with LastEventId = value }
        | _ -> state

    let private line (state: EventStreamState) (text: string) : EventStreamState * ServerEvent option =
        if text = "" then
            dispatch state
        elif text.[0] = ':' then
            state, None
        else
            match text.IndexOf ':' with
            | -1 -> field state text "", None
            | colon ->
                let value = text.Substring(colon + 1)

                let value =
                    if value.Length > 0 && value.[0] = ' ' then
                        value.Substring 1
                    else
                        value

                field state (text.Substring(0, colon)) value, None

    /// Feed one chunk: the state after it, and the events it completed, in stream order.
    let feed (state: EventStreamState) (chunk: string) : EventStreamState * ServerEvent list =
        if chunk = "" then
            state, []
        else
            let chunk =
                if state.AtStart && chunk.[0] = '﻿' then
                    chunk.Substring 1
                else
                    chunk

            let chunk =
                if state.AfterCarriageReturn && chunk.Length > 0 && chunk.[0] = '\n' then
                    chunk.Substring 1
                else
                    chunk

            let text = state.Pending + chunk
            let events = ResizeArray<ServerEvent>()
            let mutable current = { state with AtStart = false }
            let mutable lineStart = 0
            let mutable afterCarriageReturn = false
            let mutable i = 0

            while i < text.Length do
                let c = text.[i]

                if c = '\r' || c = '\n' then
                    let next, event = line current (text.Substring(lineStart, i - lineStart))
                    current <- next
                    event |> Option.iter events.Add

                    if c = '\r' && i + 1 < text.Length && text.[i + 1] = '\n' then
                        i <- i + 1
                        afterCarriageReturn <- false
                    else
                        afterCarriageReturn <- c = '\r' && i + 1 = text.Length

                    lineStart <- i + 1

                i <- i + 1

            {
                current with
                    Pending = text.Substring lineStart
                    AfterCarriageReturn = afterCarriageReturn
            },
            List.ofSeq events

    /// A chunk callback that parses what it is fed and hands each completed event to `onEvent`. It holds the parser's
    /// state, so one reader serves one stream.
    let reader (onEvent: ServerEvent -> unit) : string -> unit =
        let state = ref initial

        fun chunk ->
            let next, events = feed state.Value chunk
            state.Value <- next

            for event in events do
                onEvent event
