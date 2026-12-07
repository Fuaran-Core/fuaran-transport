# The proof leg

The retry decision and the error classifier are held to an F\* model, `RetryModel.fst`: the classifier with its
retry-after reader, the decision with its backoff, jitter, rate-limit floor, three-way maximum, deadline and five
stops, and the run of decisions over one call's failures. What it proves, what is only tested, what is assumed and
what is policy is the claims ladder, [`../proofs.json`](../proofs.json), one row per claim, held to this tree by the
`Proofs.Ladder` test family.

## How the leg runs

`pwsh ./proofs/check.ps1` is the leg; `pwsh ./run.ps1` runs it as its `proofs` stage. The leg is the Fuaran.Core proof
kit, on its **custard** leg: `proofs-kit.json` pins ONE release asset of that kit by sha256, `check.ps1` (copied once
from the kit's template and edited at its three declarations) downloads it into the gitignored `.kit/`, refuses any
other bytes, unpacks it fresh and runs the kit's engine from it. The engine installs the pinned prover (F\*
`v2026.10.11`, Z3 4.13.3, hash-pinned per operating system) under the gitignored `.fstar/v2026.10.11/`, then:

1. **Checks** the model from a cold cache, under `--z3rlimit 40 --quake 3 --report_assumes error`, and measures it
   against its declared budget in `modules.json` (it takes about seven seconds on the development machine). `-Runs 3`
   (`run.ps1 -ProofRuns 3`) repeats it; `-Strict` makes an incomplete budget declaration red.
2. **Extracts** the model in one Custard run (`--codegen FSharp --custard_split`), and holds `oracle/` byte for byte to
   what the prover writes: `RetryModel.fs`, the support library `FStarCustard.fs` and `Custard.fsproj`, and nothing
   else. `oracle/` is never edited and never formatted; a model edit without `-Extract` is a red leg. The oracle
   project is built as generated and checked for independence: it reaches FSharp.Core, `Prims` and its own modules,
   and no production code, so a differential can never compare production with itself.
3. **The Fable side** (`../tests/Fuaran.Transport.Tests/Fable/`): the leg cuts the stand-in for the support library
   from the generated file, holds it byte for byte, transpiles the project with the repository's `fable` tool and runs
   its runner under Node. The runner checks a few of the model's answers outright and holds its fingerprint over a
   fixed corpus to the value the .NET host computes.
4. **The host step**: `dotnet run --project tests/Fuaran.Transport.Tests -- --filter Proofs.Oracle` (the differential:
   the extracted model beside the shipped decision, classifier and loop over generated inputs, the laws read without
   the model, the broken variants that must be refused, and the fingerprint) and `--filter Proofs.Ladder` (the ladder
   held to the tree, and the extraction held to its checked operators).

The differential also runs under Fable, with the rest of the shared suite, from `../tests/Fuaran.Transport.Tests/Node/`
(`run.ps1`'s `fable` stage). That is a test host, which may reach production; the Fable oracle directory above may not.

## What is in the model

The model opens nothing: its option type is its own, so the extraction references `Prims` and nothing else, and the
Fable stand-in needs the `Prims` block alone. A span is its count of ticks (100 ns), a signed 64-bit integer; the
decision reads it in whole milliseconds, as the shipped code does. Every arithmetic operation of every extracted
definition is one of six checked operators (`add64`, `sub64`, `mul64`, `div64`, `add32`, `sub32`) whose precondition is
that the exact result fits, so the model type-checking is the statement that nothing overflows; `Proofs.Ladder` holds
the extraction to performing arithmetic nowhere else.

What the model does NOT model is in its header and in the ladder's `assumed` rows: the jitter's floating-point
product (the model takes the share it yields, and every theorem holds for every share); finding a header by name and
trimming its value; a span under Fable that is not a tick count; and the loop's interleaving with real time. One
theorem is conditional, and says so in its name's row: the waits of a run sum to at most the deadline when the host's
clock never goes backwards and each wait is slept in full (`paced`).

The model sets `--fuel 0 --ifuel 0` and raises them per section. The two non-linear facts it needs (the rate-limit
floor's guard is the saturating product; the doubling loop is its closed form) are separate lemmas with their
arithmetic supplied, never left to the solver's search.

## Budgets

`modules.json` declares the model's cold-run budget, seeded at two times the slowest cold run observed and floored at
twenty seconds. The leg prints the measurement beside the budget on its green line; an overshoot is a recorded cost
finding, never a red leg. A check that finishes in under a second is refused as a probable read of a warm cache.

## Changing the model

Edit `RetryModel.fst`, then `pwsh ./proofs/check.ps1 -Extract` to rewrite `oracle/` and the Fable stand-in, and commit
them with the model. A change to any answer of the model moves the fingerprint
(`../tests/Fuaran.Transport.Tests/Fable/OracleFingerprint.fs`), which both hosts will name. A new lemma needs a row in
`../proofs.json`, or `Proofs.Ladder` is red. Moving to a newer kit is moving the pin in `proofs-kit.json`.
