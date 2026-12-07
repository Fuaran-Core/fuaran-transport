// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Fable oracle's runner, run under Node by the proof leg: the extracted model over its fixed corpus must
/// fingerprint as it does on .NET, and a few answers are checked outright. An expectation that fails is an uncaught
/// exception, so the process exits non-zero and the leg is red. This directory is held to the leg's independence
/// guard, so this file reaches the extracted module and nothing else.
module FableOracleMain

let private expect (what: string) (holds: bool) =
    if not holds then
        failwithf "the extracted oracle disagrees under Fable: %s" what

let private second: bigint = 10000000I

let private policy: RetryModel.policy = {
    max_attempts = 3I
    initial_backoff = second
    max_backoff = 30I * second
    rate_limit_floor = RetryModel.ONone
}

let private input: RetryModel.input = {
    attempt = 2I
    failure = RetryModel.Transient(503I, RetryModel.OSome(5I * second))
    elapsed = 0I
    deadline = 60I * second
    jitter = 0I
    cancelled = false
    chunk_delivered = false
}

expect
    "decide: the server's five seconds outlast the two-second backoff's lower half"
    (RetryModel.decide policy input = RetryModel.Wait(5I * second))

expect
    "decide: the same wait past a four-second deadline stops"
    (RetryModel.decide policy { input with deadline = 4I * second } = RetryModel.Stop RetryModel.DeadlineReached)

expect
    "decide: the third attempt is the last"
    (RetryModel.decide policy { input with attempt = 3I } = RetryModel.Stop RetryModel.AttemptsExhausted)

expect
    "classify: the refusal marker comes before the status"
    (RetryModel.classify true 503I (RetryModel.OSome [ 49I; 50I ]) = RetryModel.Refused)

expect
    "classify: a 429 carrying \"12\" is transient with twelve seconds"
    (RetryModel.classify false 429I (RetryModel.OSome [ 49I; 50I ]) = RetryModel.Transient(
        429I,
        RetryModel.OSome(12I * second)
    ))

expect "classify: a 404 is permanent" (RetryModel.classify false 404I RetryModel.ONone = RetryModel.Permanent 404I)

let private actual = OracleFingerprint.fingerprint ()

expect
    (sprintf "the model's fingerprint is %A on .NET and %A here" OracleFingerprint.expected actual)
    (actual = OracleFingerprint.expected)

printfn "fable oracle: green (fingerprint %A)" actual
