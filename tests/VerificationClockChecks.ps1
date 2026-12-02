#requires -Version 7.4

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptDirectory = Join-Path $PSScriptRoot '..\scripts'

function Read-VerificationScript([string]$Name) {
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $scriptDirectory $Name), [ref]$tokens, [ref]$errors)
    if ($errors) { throw ($errors -join [Environment]::NewLine) }
    $ast
}

function Test-KuGouSampleClock {
    $functions = (Read-VerificationScript 'Verify-Rifflo-KuGou.ps1').FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -in 'Read-SteadyWindow', 'Test-All', 'Test-AdvancingCounts', 'Save-DynamicSong'
    }, $false)
    foreach ($function in $functions) {
        $source = $function.Extent.Text.Replace('[Diagnostics.Stopwatch]::GetTimestamp()', '(Get-FixtureTicks)').
            Replace('[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()', '(Get-FixtureUtc)')
        . ([scriptblock]::Create($source))
    }

    $frequency = [Diagnostics.Stopwatch]::Frequency
    $samplesToRead = [System.Collections.Generic.Queue[object]]::new()
    $timeouts = [System.Collections.Generic.List[int]]::new()
    $script:fixtureTicks = 10 * $frequency
    $script:writtenSamples = $null
    $script:assertion = $null
    $visualFloor = 0.01
    function Get-FixtureTicks { $script:fixtureTicks }
    function Get-FixtureUtc { 10000 }
    function Get-LiveDiagnostics { $samplesToRead.Dequeue() }
    function Read-LiveSample($Diagnostic) { [pscustomobject]@{ rifflo = $Diagnostic; bandEvidence = @{ peak = .5 } } }
    function Save-Evidence($Name, $Value) { $script:writtenSamples = $Value }
    function Test-AudibleKuGouCapture($Sample) { $true }
    function Add-Assertion($Name, $Passed, $Detail) { $script:assertion = @{ passed = $Passed; detail = $Detail } }
    function Wait-Observation($Description, [scriptblock]$Observe, [scriptblock]$Condition, [int]$Seconds) {
        $timeouts.Add($Seconds)
        while ($samplesToRead.Count -gt 0) {
            $sample = & $Observe
            $script:fixtureTicks = [Math]::Max($script:fixtureTicks, $sample.stopwatchTimestamp)
            if (& $Condition $sample) { return $sample }
        }
        throw "No fresh sample for '$Description'."
    }

    $observations = @(
        @{ id = 'too early'; ticksMs = 12399; wallMs = 90000 }
        @{ id = 'at boundary'; ticksMs = 12400; wallMs = 92000 }
        @{ id = 'first'; ticksMs = 12500; wallMs = 13000 }
        @{ id = 'duplicate'; ticksMs = 12500; wallMs = 99000 }
        @{ id = 'out of order'; ticksMs = 12499; wallMs = 100000 }
        @{ id = 'rollback'; ticksMs = 12600; wallMs = 2100 }
        @{ id = 'forward'; ticksMs = 12700; wallMs = 250000 }
        @{ id = 'second rollback'; ticksMs = 12800; wallMs = 2300 }
    )
    for ($index = 0; $index -lt $observations.Count; $index++) {
        $row = $observations[$index]
        # The diagnostic timestamp and frequency already exist in the v0.1.2 release.
        $samplesToRead.Enqueue([pscustomobject]@{
            id = $row.id; unixTimeMs = $row.wallMs; stopwatchTimestamp = [long]($row.ticksMs * ($frequency / 1000))
            stopwatchFrequency = $frequency; title = 'Fixture song'; artist = 'Fixture artist'
            packetCount = $index; fftCount = $index; bands = @(($index + 1) / 10); audioMatch = $null
        })
    }

    $series = @(Read-SteadyWindow 'clock fixture' 2400 4)
    if (($series.rifflo.id -join ',') -cne 'first,rollback,forward,second rollback' -or
        ($timeouts -join ',') -ne '9,6,6,6' -or ($script:writtenSamples.rifflo.unixTimeMs -join ',') -ne '13000,2100,250000,2300') {
        throw 'KuGou sampling did not preserve the settle deadline, reject stale data, or retain UTC evidence.'
    }
    Write-Output 'PASS KuGou sampling uses fresh stopwatch observations across forward and backward wall-clock changes'
    Save-DynamicSong 'fixture song' $series 'Fixture song'
    if (!$script:assertion.passed -or $script:assertion.detail.spanMs -ne 300) {
        throw 'The KuGou evidence span must be 300 milliseconds across a wall-clock rollback.'
    }
    Write-Output 'PASS KuGou song evidence reports the elapsed stopwatch duration'
}

function Test-EdgePhaseClock {
    $assignment = (Read-VerificationScript 'Verify-Rifflo-EdgeSharedTree.ps1').Find({
        param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -ceq '$summary'
    }, $true)
    $calculateSummary = [scriptblock]::Create($assignment.Extent.Text)
    $selected = @{ sourceAppUserModelId = 'fixture Edge' }
    $frequency = [Diagnostics.Stopwatch]::Frequency
    $samples = @(foreach ($phase in 'rollback', 'forward') {
        $start = if ($phase -eq 'rollback') { 10 } else { 20 }
        $wallStart = if ($phase -eq 'rollback') { 16000 } else { 1000 }
        $wallEnd = if ($phase -eq 'rollback') { 1000 } else { 16000 }
        foreach ($index in 0, 1) {
            [pscustomobject]@{
                phase = $phase; stopwatchTimestamp = ($start + 2 * $index) * $frequency
                unixTimeMs = if ($index -eq 0) { $wallStart } else { $wallEnd }
                lowPage = @{ time = $index }; highPage = @{ time = $index }
                rifflo = @{ source = 'fixture Edge'; title = 'Fixture tone'; spectrumMode = 'AutomaticPreset'
                    spectrumReason = 'AmbiguousSource'; captureRunning = $false }
            }
        }
    })
    $rawSamples = @(foreach ($row in @(
        @{ tick = 9; wall = 7000; high = .9 }
        @{ tick = 10; wall = 16000; high = .3 }
        @{ tick = 11; wall = 950; high = .3 }
        @{ tick = 12; wall = 1000; high = .3 }
        @{ tick = 21; wall = 90000; high = .2 }
        @{ tick = 23; wall = 7000; high = .9 }
    )) {
        [pscustomobject]@{
            stopwatchTimestamp = $row.tick * $frequency; stopwatchFrequency = $frequency; unixTimeMs = $row.wall
            lowAmplitude = .3; highAmplitude = $row.high
        }
    })
    . $calculateSummary
    $rollback = $summary | Where-Object phase -EQ 'rollback'
    $forward = $summary | Where-Object phase -EQ 'forward'
    if ($rollback.rawSamples -ne 3 -or $rollback.rawBothAudibleSamples -ne 3 -or $forward.rawSamples -ne 1 -or
        $forward.rawBothAudibleSamples -ne 1 -or [Math]::Abs($forward.rawHighMean - .2) -gt .0001) {
        throw 'The Edge phase summary dropped valid probe samples or included observations outside their phase.'
    }
    Write-Output 'PASS Edge phase evidence joins probe rows across rollback and forward changes without mixing phases'
}

$failed = 0
foreach ($check in 'Test-KuGouSampleClock', 'Test-EdgePhaseClock') {
    try { & $check }
    catch {
        $failed++
        Write-Error "$check failed. $($_.Exception.Message)" -ErrorAction Continue
    }
}
exit [int]($failed -ne 0)
