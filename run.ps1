#Requires -Version 7.0
<#
.SYNOPSIS
    Check the Fuaran.Transport repository: tools, the publication boundary, formatting, build, the package and its
    suite on .NET, the suite under Fable, and the proof leg.

.DESCRIPTION
    Drop into this directory and run one command: `pwsh ./run.ps1`. Needs PowerShell 7, git, the .NET SDK that
    global.json pins, and Node 22 or later (for the Fable stage and the proof leg). Stages, in order; the first failure stops the run and
    exits non-zero, naming the stage:

      1. tools     dotnet tool restore (Fantomas, Fable).
      2. boundary  the publication-boundary sweep: every tracked file, and every untracked file git does not ignore,
                   read line by line against the rules in tests/Fuaran.Transport.Tests/publication-boundary.json. Each
                   rule must first match its own example, so no rule can be edited into silence.
      3. format    fantomas --check over src/ and tests/.
      4. build     dotnet build Fuaran.Transport.slnx.
      5. tests     the library packed to artifacts/pack/, then the Expecto suite: the shared cases (the seam's types,
                   byte bodies and byte streams, the event-stream parser, the retry decision and the retry loop with its
                   classifier, against a virtual sleeper), and the package cases, which read the nupkg just packed (its
                   dependency set, its fable/ sources) and evaluate the generated oracle project as not packable.
      6. fable     the shared cases under Fable: tests/Fuaran.Transport.Tests/Node transpiled with the repository's
                   `fable` tool (it compiles the library from its sources, by project reference) and run under Node.
                   The differential against the proved model is among them.
      7. proofs    the proof leg, pwsh ./proofs/check.ps1: the pinned kit checks the model of the retry decision and
                   the error classifier from a cold cache, holds the committed extraction byte for byte, builds the
                   generated oracle project, runs the Fable oracle under Node, and runs the .NET host's Proofs.Oracle
                   and Proofs.Ladder families. It downloads the kit and the prover it pins on first use, each verified
                   against its sha256. One run of the model by default; -ProofRuns 3 -Strict is the recorded form.

    Every stage seeds $global:LASTEXITCODE before it runs, so a stage that is skipped, or that runs no native command,
    cannot inherit another stage's verdict. A skipped stage reports SKIPPED, never PASS.

.PARAMETER SkipFormat
    Skip stage 3 while iterating.

.PARAMETER SkipBuild
    Skip stage 4. Stage 5 then builds what it needs itself.

.PARAMETER SkipTests
    Skip stage 5.

.PARAMETER SkipFable
    Skip stage 6.

.PARAMETER SkipProofs
    Skip stage 7. The publish workflow passes it: the leg needs the prover, and runs in the release's own local gate
    on the commit to be tagged.

.PARAMETER ProofRuns
    How many cold runs of the model stage 7 makes (default 1).

.PARAMETER Strict
    Make an incomplete declaration in proofs/modules.json red in stage 7.

.PARAMETER KitAsset
    A local copy of the pinned kit asset for stage 7 to use instead of downloading it; it is held to the same sha256.
#>
[CmdletBinding()]
param(
    [switch] $SkipFormat,
    [switch] $SkipBuild,
    [switch] $SkipTests,
    [switch] $SkipFable,
    [switch] $SkipProofs,
    [ValidateRange(1, 9)]
    [int] $ProofRuns = 1,
    [switch] $Strict,
    [string] $KitAsset
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Write-Stage([string] $Name) { Write-Host "`n=== $Name ===" -ForegroundColor Cyan }
function Write-Skip([string] $Name, [string] $Why) { Write-Host "`n=== ${Name}: SKIPPED ($Why) ===" -ForegroundColor Yellow }

function Stop-OnFailure([string] $Name) {
    if ($global:LASTEXITCODE -ne 0) {
        Write-Host "FAIL - $Name (exit $global:LASTEXITCODE)" -ForegroundColor Red
        exit $global:LASTEXITCODE
    }
    Write-Host "PASS - $Name" -ForegroundColor Green
}

# 1. tools
Write-Stage "tools"
$global:LASTEXITCODE = 0
dotnet tool restore
Stop-OnFailure "tools"

# 2. boundary
Write-Stage "boundary"
$global:LASTEXITCODE = 0
$rulesPath = "tests/Fuaran.Transport.Tests/publication-boundary.json"
$rules = @((Get-Content -Raw -LiteralPath $rulesPath | ConvertFrom-Json).rules)
if ($rules.Count -eq 0) {
    Write-Host "the rule file $rulesPath holds no rule: a sweep of nothing would pass" -ForegroundColor Red
    $global:LASTEXITCODE = 1
}
$compiled = @(
    foreach ($rule in $rules) {
        $regex = [regex]::new($rule.pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if (-not $regex.IsMatch($rule.example)) {
            Write-Host "rule '$($rule.id)' does not match its own example: '$($rule.example)'" -ForegroundColor Red
            $global:LASTEXITCODE = 1
        }
        [pscustomobject]@{ Id = $rule.id; Regex = $regex; Say = $rule.say }
    }
)
$files = @(git -c core.quotepath=off ls-files --cached --others --exclude-standard)
if ($LASTEXITCODE -ne 0) { Stop-OnFailure "boundary (git ls-files)" }
$swept = 0
$hits = 0
foreach ($file in $files) {
    if ($file -eq $rulesPath -or -not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path $PSScriptRoot $file))
    if ([Array]::IndexOf($bytes, [byte]0) -ge 0) { continue }
    $swept++
    $lines = [System.Text.Encoding]::UTF8.GetString($bytes) -split "`r`n|`n|`r"
    for ($i = 0; $i -lt $lines.Count; $i++) {
        foreach ($rule in $compiled) {
            if ($rule.Regex.IsMatch($lines[$i])) {
                Write-Host "${file}:$($i + 1): [$($rule.Id)] $($rule.Say)" -ForegroundColor Red
                $hits++
            }
        }
    }
}
Write-Host "swept $swept file(s) against $($compiled.Count) rule(s): $hits finding(s)"
if ($hits -gt 0) { $global:LASTEXITCODE = 1 }
Stop-OnFailure "boundary"

# 3. format
if ($SkipFormat) {
    Write-Skip "format" "-SkipFormat"
}
else {
    Write-Stage "format"
    $global:LASTEXITCODE = 0
    dotnet fantomas --check src tests
    Stop-OnFailure "format"
}

# 4. build
if ($SkipBuild) {
    Write-Skip "build" "-SkipBuild"
}
else {
    Write-Stage "build"
    $global:LASTEXITCODE = 0
    dotnet build Fuaran.Transport.slnx --nologo -c Debug
    Stop-OnFailure "build"
}

# 5. tests
if ($SkipTests) {
    Write-Skip "tests" "-SkipTests"
}
else {
    Write-Stage "tests"
    $packOut = Join-Path "artifacts" "pack"
    if (Test-Path -LiteralPath $packOut) { Remove-Item -LiteralPath $packOut -Recurse -Force }
    $global:LASTEXITCODE = 0
    $project = Join-Path "src" "Fuaran.Transport" "Fuaran.Transport.fsproj"
    if ($SkipBuild) {
        dotnet pack $project -c Debug -o $packOut --nologo
    }
    else {
        dotnet pack $project -c Debug -o $packOut --nologo --no-build
    }
    Stop-OnFailure "tests (pack src/Fuaran.Transport)"

    $global:LASTEXITCODE = 0
    if ($SkipBuild) {
        dotnet run --project tests/Fuaran.Transport.Tests -c Debug -- --summary
    }
    else {
        dotnet run --project tests/Fuaran.Transport.Tests -c Debug --no-build -- --summary
    }
    Stop-OnFailure "tests (Fuaran.Transport.Tests)"
}

# 6. fable
if ($SkipFable) {
    Write-Skip "fable" "-SkipFable"
}
else {
    Write-Stage "fable"
    $nodeProject = Join-Path "tests" "Fuaran.Transport.Tests" "Node"
    $nodeOut = Join-Path $nodeProject "output"
    $global:LASTEXITCODE = 0
    dotnet fable (Join-Path $nodeProject "Fuaran.Transport.Tests.Node.fsproj") -o $nodeOut --noCache
    Stop-OnFailure "fable (transpile tests/Fuaran.Transport.Tests/Node)"

    $global:LASTEXITCODE = 0
    $node = Get-Command node -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $node) {
        Write-Host "the Node runner needs node, and there is no node on PATH" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        & $node.Source (Join-Path $nodeOut "Main.js")
    }
    Stop-OnFailure "fable (the shared cases under Node)"
}

# 7. proofs
if ($SkipProofs) {
    Write-Skip "proofs" "-SkipProofs"
}
else {
    Write-Stage "proofs"
    $legArgs = @("-Runs", $ProofRuns)
    if ($Strict) { $legArgs += "-Strict" }
    if ($KitAsset) { $legArgs += @("-KitAsset", $KitAsset) }
    $global:LASTEXITCODE = 0
    pwsh -NoProfile -File (Join-Path "proofs" "check.ps1") @legArgs
    Stop-OnFailure "proofs"
}

Write-Host "`nEvery stage that ran passed." -ForegroundColor Green
