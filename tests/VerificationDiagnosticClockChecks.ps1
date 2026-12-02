#requires -Version 7.4

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scripts = Join-Path $PSScriptRoot '..\scripts'
. (Join-Path $scripts 'Rifflo.Verification.Helpers.ps1')
. (Join-Path $scripts 'Rifflo.Verification.Appearance.ps1')
. (Join-Path $scripts 'Rifflo.Verification.Spectrum.ps1')

function Get-VerificationNode([string]$File, [scriptblock]$Predicate) {
    $tokens = $null
    $errors = $null
    $tree = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $scripts $File), [ref]$tokens, [ref]$errors)
    if ($errors) { throw $errors[0].Message }
    $node = $tree.Find($Predicate, $true)
    if ($null -eq $node) { throw "Could not find test target in $File" }
    $node
}

. ([scriptblock]::Create((Get-VerificationNode 'Verify-Rifflo-EdgeAttribution.ps1' {
    param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Read-TrackSamples'
}).Extent.Text))

function New-Snapshot([long]$ElapsedMs, [long]$WallMs, [double]$Offset = 0, [string]$Title = 'Long') {
    [pscustomobject]@{
        stopwatchTimestamp = 100000000 + $ElapsedMs * 3000; stopwatchFrequency = 3000000; unixTimeMs = $WallMs
        title = $Title; artist = 'Artist'; captionRevision = 1; x = 0; y = 0; width = 200; height = 40
        overlayLayout = @{ captionScrolling = $Title -ne 'Short'; captionOffset = $Offset; captionContentWidth = 250;
            caption = @{ width = 160 }; spectrum = @{ width = 120 } }
        visible = $true; capturing = $true; captureRunning = $true; state = 'Playing'; packetCount = 1; fftCount = 1; drawCount = 1
    }
}

function Wait-Diagnostics([string]$Description, [scriptblock]$Condition, [int]$Seconds = 15) {
    while ($script:snapshots.Count) {
        $candidate = $script:snapshots.Dequeue()
        if (& $Condition $candidate) { return $candidate }
    }
    throw "$Description rejected the available diagnostic samples."
}

function Save-Evidence($Name, $Data) { }
function Save-OverlayImage($Name) { }
function Set-Playback($Player, $Title, $Audio, $Artist, $AlbumTitle, $TrackNumber) { }
function Add-Assertion($Label, $Passed, $Details) {
    if (!$Passed) { throw "$Label failed" }
    $script:lastAssertion = $Details
    if ($Details -is [hashtable] -and $Details.ContainsKey('outboundDipPerSecond')) { $script:timing = $Details }
}

$failures = [Collections.Generic.List[string]]::new()
function Test-Case([string]$Name, [scriptblock]$Run) {
    try {
        & $Run
        Write-Output "PASS $Name"
    } catch {
        $failures.Add("$Name failed. $($_.Exception.Message)")
    }
}

foreach ($trace in @(
    @{ name = 'a backward wall step'; wall = @(100000, 41000, 42000, 43000, 44000, 45000, 46000, 47000) },
    @{ name = 'a forward wall step'; wall = @(100000, 101000, 102000, 163000, 164000, 165000, 226000, 227000) }
)) {
    Test-Case "Marquee timing across $($trace.name)" {
        $offsets = @(0, 0, 15, 45, 75, 90, 90, 0)
        $script:snapshots = [Collections.Generic.Queue[object]]::new()
        $script:snapshots.Enqueue((New-Snapshot -1000 99000 0 'Short'))
        for ($i = 0; $i -lt $offsets.Count; $i++) {
            $script:snapshots.Enqueue((New-Snapshot ($i * 1000) $trace.wall[$i] $offsets[$i]))
        }
        Measure-CaptionScroll $null 'Long' 'Artist' 'loop'
        if ($script:timing.firstMovementMs -ne 2000 -or $script:timing.outboundDipPerSecond -ne 30 -or $script:timing.sampledEndHoldMs -ne 1000) {
            throw 'Reported movement, speed or dwell did not follow the sample clock.'
        }
    }
}

Test-Case 'Same-caption track revision after a backward wall step' {
    $script:snapshots = [Collections.Generic.Queue[object]]::new()
    $script:snapshots.Enqueue((New-Snapshot 0 100000 0 'Short'))
    $script:snapshots.Enqueue((New-Snapshot 1000 101000 30))
    $reset = New-Snapshot 2000 42000
    $reset.captionRevision = 2
    $script:snapshots.Enqueue($reset)
    Test-SameCaptionNewTrack $null 'Long' 'Artist'
    if ($script:lastAssertion.afterRevision -ne 2) { throw 'The new caption revision was lost.' }
}

Test-Case 'Spectrum snapshots advance during a backward wall step' {
    $silence = New-Snapshot 0 100000
    $script:snapshots = [Collections.Generic.Queue[object]]::new()
    $script:snapshots.Enqueue($silence)
    $script:snapshots.Enqueue((New-Snapshot 7000 47000))
    $observed = @(Read-SpectrumSamples $silence 2)
    if ($observed.Count -ne 2 -or (Get-DiagnosticElapsedSeconds $observed[0] $observed[1]) -ne 7) {
        throw 'The diagnostic samples did not retain their seven-second span.'
    }
}

Test-Case 'TrackSwitch accepts a settled snapshot after a backward wall step' {
    $first = New-Snapshot 0 100000
    $settled = New-Snapshot 1000 41000
    function Test-SilentSpectrum($Sample) { $true }
    foreach ($description in @('*settled bars*', '*silent signal bars settle to zero*')) {
        $command = Get-VerificationNode 'Verify-Rifflo-TrackSwitch.ps1' {
            param($node) $node -is [System.Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'Wait-Observation' -and $node.CommandElements[1].Extent.Text -like $description
        }
        $condition = $command.CommandElements[3].ScriptBlock.GetScriptBlock()
        if ((& $condition $first) -or !(& $condition $settled)) { throw "$description did not distinguish the settled sample." }
    }
}

Test-Case 'Idle preview uses diagnostic sample order' {
    $minimized = New-Snapshot 0 100000
    $restored = New-Snapshot 1000 41000
    $command = Get-VerificationNode 'Verify-Rifflo.ps1' {
        param($node) $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-Assertion' -and
            $node.CommandElements[1].Value -eq 'idle preview follows the settings window state'
    }
    $condition = [scriptblock]::Create($command.CommandElements[2].Extent.Text)
    if (!(& $condition)) { throw 'Preview restoration was rejected after the backward wall step.' }
}

Test-Case 'Performance reports diagnostic duration independently of UTC' {
    $script:performanceSamples = [Collections.Generic.Queue[object]]::new()
    $script:performanceSamples.Enqueue((New-Snapshot 0 100000))
    $script:performanceSamples.Enqueue((New-Snapshot 2000 42000))
    function Get-ProcessSample($Process) {
        [pscustomobject]@{ cpuSeconds = 1; privateWorkingSetBytes = 1MB; diagnostics = $script:performanceSamples.Dequeue() }
    }
    $summary = Measure-RiffloPhase $null 'fixture' 1
    if ($summary.diagnosticTimeSpanSeconds -ne 2) { throw "The two-second trace reports $($summary.diagnosticTimeSpanSeconds) seconds." }
}

Test-Case 'EdgeAttribution retains two snapshots taken at the same wall time' {
    $script:edgeSamples = [Collections.Generic.Queue[object]]::new()
    $script:edgeSamples.Enqueue((New-Snapshot 0 100000))
    $script:edgeSamples.Enqueue((New-Snapshot 1000 100000))
    function Read-JsonSnapshot($Path) {
        if ($script:edgeSamples.Count) { $script:edgeSnapshot = $script:edgeSamples.Dequeue() }
        $script:edgeSnapshot
    }
    $observed = @(Read-TrackSamples 'unused' 'Long')
    if ($observed.Count -ne 2) { throw "Only $($observed.Count) of two distinct snapshots survived deduplication." }
}

if ($failures.Count) { throw ($failures -join "`n") }
