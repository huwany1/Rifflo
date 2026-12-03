#requires -Version 7.4

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptDirectory = Join-Path $PSScriptRoot '..\scripts'
$testRoot = [IO.Directory]::CreateTempSubdirectory('Rifflo Verification Workflow ')
try {
    $animationScript = Join-Path $scriptDirectory 'Verify-Rifflo-Animation.ps1'
    $publishDirectory = Join-Path $testRoot.FullName 'missing release'
    $evidenceDirectory = Join-Path $testRoot.FullName 'evidence'
    $missingRelease = "Release executable not found at $(Join-Path $publishDirectory 'Rifflo.exe')."
    $cases = @(
        @{
            label = 'Animation rejects conflicting switches that skip all measurements'
            switches = @{ DesktopChecksOnly = $true; SkipDesktopChecks = $true }
            expected = '-DesktopChecksOnly cannot be combined with -SkipDesktopChecks.'
        }
        @{
            label = 'Animation rejects a pixel capture with no eligible scenarios'
            switches = @{ DesktopPixelsOnly = $true; Scenarios = @('idle', 'hidden') }
            expected = '-DesktopPixelsOnly requires at least one of the static, live, preset or marquee scenarios.'
        }
        @{
            label = 'Animation accepts a pixel capture with an eligible scenario'
            switches = @{ DesktopPixelsOnly = $true; Scenarios = @('idle', 'live') }
            expected = $missingRelease
        }
        @{
            label = 'Animation preflight accepts any scenario list'
            switches = @{ Preflight = $true; DesktopPixelsOnly = $true; Scenarios = @('idle', 'hidden') }
            expected = $missingRelease
        }
    )

    $failures = [Collections.Generic.List[string]]::new()
    foreach ($case in $cases) {
        $switches = $case.switches
        $actual = try {
            & $animationScript -PublishDirectory $publishDirectory -EvidenceDirectory $evidenceDirectory @switches
        } catch { $_.Exception.Message }
        if ($actual -cne $case.expected -or (Test-Path -LiteralPath $evidenceDirectory)) {
            $failures.Add("$($case.label). Observed: $actual")
        } else { Write-Output "PASS $($case.label)" }
    }

    $animationCheckout = $testRoot.CreateSubdirectory('Animation evidence checkout')
    try {
        $animationScripts = $animationCheckout.CreateSubdirectory('scripts')
        $animationRunner = Join-Path $animationScripts.FullName 'Verify-Rifflo-Animation.ps1'
        Copy-Item -LiteralPath $animationScript -Destination $animationRunner
        $animationHelpers = Join-Path $animationScripts.FullName 'Rifflo.Verification.Helpers.ps1'
        Copy-Item -LiteralPath (Join-Path $scriptDirectory 'Rifflo.Verification.Helpers.ps1') -Destination $animationHelpers
        Add-Content -LiteralPath $animationHelpers @'
function Assert-RiffloLaunchShell($Executable) { 'asInvoker' }
function Invoke-VerificationSdk($Dotnet) { $global:LASTEXITCODE = 6 }
'@
        $release = $animationCheckout.CreateSubdirectory('mock release')
        [IO.File]::WriteAllText((Join-Path $release.FullName 'Rifflo.exe'), '')
        $animationEvidence = $animationCheckout.CreateSubdirectory('evidence')
        $staleNames = @('environment.json', 'comparisons.json', 'preflight.json', 'composed-desktop.json')
        foreach ($name in $staleNames + 'notes.txt') {
            [IO.File]::WriteAllText((Join-Path $animationEvidence.FullName $name), 'previous run')
        }
        $runArgs = @{ PublishDirectory = $release.FullName; EvidenceDirectory = $animationEvidence.FullName; Preflight = $true }
        $lockPath = Join-Path $animationEvidence.FullName '.phase.lock'
        $evidenceLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        try {
            $actual = try { & $animationRunner @runArgs } catch { $_.Exception.Message }
            $remaining = @($staleNames | Where-Object { [IO.File]::Exists((Join-Path $animationEvidence.FullName $_)) })
            if ($actual -notlike 'Another animation verification run is using*' -or $remaining.Count -ne $staleNames.Count -or
                [IO.File]::Exists((Join-Path $animationEvidence.FullName 'assertions.json'))) {
                $failures.Add("A concurrent animation verification changed the active run evidence. Observed: $actual")
            } else { Write-Output 'PASS Concurrent animation verification leaves evidence untouched' }
        } finally { $evidenceLock.Dispose() }

        $actual = try { & $animationRunner @runArgs } catch { $_.Exception.Message }
        $remaining = @($staleNames | Where-Object { [IO.File]::Exists((Join-Path $animationEvidence.FullName $_)) })
        $lastError = Get-Content -LiteralPath (Join-Path $animationEvidence.FullName 'error.json') -Raw | ConvertFrom-Json
        if ($actual -cne 'Building the Windows playback fixture failed.' -or $remaining.Count -gt 0 -or $lastError.message -cne $actual -or
            [IO.File]::ReadAllText((Join-Path $animationEvidence.FullName 'notes.txt')) -cne 'previous run') {
            $failures.Add("Animation verification mixed old results with the current run. Observed: $actual. Stale files: $remaining")
        } else { Write-Output 'PASS Reused animation directory contains the current result and preserves unrelated files' }
    } finally { $animationCheckout.Delete($true) }

    & {
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($animationScript, [ref]$null, [ref]$null)
        $measure = $ast.Find({
            param($node) $node -is [System.Management.Automation.Language.IfStatementAst] -and
                $node.Clauses[0].Item1.Extent.Text -ceq '$Preflight'
        }, $true)
        $runMeasurements = [scriptblock]::Create('& ' + $measure.ElseClause.Extent.Text)
        $DesktopPixelsOnly = $true
        $DesktopChecksOnly = $false
        $DesktopCaptureMethod = 'GDI'
        $pixelScenarios = $Scenarios = @('live')
        $script:clockFrequency = [Diagnostics.Stopwatch]::Frequency
        $captureOrder = [Collections.Generic.List[int]]::new()
        function Get-Diagnostics { [pscustomobject]@{ stopwatchTimestamp = 1; stopwatchFrequency = $script:clockFrequency; spectrumFrames = @() } }
        function Set-AnimationScenario($Scene) { }
        function Set-TrayAnimationRate($Rate) { }
        function Measure-DesktopPixels($Scene, $Rate) { $captureOrder.Add($Rate) }
        function Save-Evidence($Name, $Data) { }

        foreach ($case in @(
            @{ label = 'default order'; reverse = $false; rates = @(); expected = '30,60' }
            @{ label = 'reverse order'; reverse = $true; rates = @(); expected = '60,30' }
            @{ label = 'explicit order'; reverse = $true; rates = @(30); expected = '30' }
        )) {
            $RateOrder = $case.rates
            $ReverseOrder = $case.reverse
            $captureOrder.Clear()
            & $runMeasurements
            if (($captureOrder -join ',') -cne $case.expected) {
                $failures.Add("Pixel captures ignored $($case.label). Observed: $($captureOrder -join ',').")
            } else { Write-Output "PASS Pixel captures follow $($case.label)" }
        }
    }

    $dispatchScripts = $testRoot.CreateSubdirectory('Edge dispatch scripts')
    try {
        Copy-Item -LiteralPath (Join-Path $scriptDirectory 'Verify-Rifflo.ps1') -Destination $dispatchScripts.FullName
        Set-Content -LiteralPath (Join-Path $dispatchScripts.FullName 'Verify-Rifflo-EdgeSharedTree.ps1') -Value @'
param([string]$PublishDirectory, [string]$EvidenceDirectory, [switch]$KeepTemporaryFiles)
[pscustomobject]@{ publish = $PublishDirectory; evidence = $EvidenceDirectory; keep = [bool]$KeepTemporaryFiles }
exit 2
'@
        $launcher = Join-Path $dispatchScripts.FullName 'Verify-Rifflo.ps1'
        $dispatch = & $launcher -Mode EdgeSharedTree -PublishDirectory $publishDirectory -EvidenceDirectory $evidenceDirectory -KeepTemporaryFiles
        if ($LASTEXITCODE -ne 2 -or !$dispatch.keep -or $dispatch.publish -cne $publishDirectory -or $dispatch.evidence -cne $evidenceDirectory) {
            $failures.Add('EdgeSharedTree did not preserve the temporary-files option, paths and child exit code.')
        } else { Write-Output 'PASS EdgeSharedTree forwards paths and the temporary-files option and preserves the child exit code' }
    } finally {
        $dispatchScripts.Delete($true)
    }

    & {
        . (Join-Path $scriptDirectory 'Rifflo.Verification.Helpers.ps1')
        $fixtureRoot = $testRoot.CreateSubdirectory('fixture restarts')
        $script:tempDir = $fixtureRoot.FullName
        $script:ownedProcesses = [Collections.Generic.List[Diagnostics.Process]]::new()
        $commandPath = Join-Path $script:tempDir 'Switch.json'
        $statusPath = Join-Path $script:tempDir 'Switch.status.json'
        function Start-PlaybackFixtureExecutable([string[]]$ArgumentList) {
            if ($ArgumentList[0].Trim('"') -cne $commandPath -or $ArgumentList[1] -cne 'Rifflo.Verification.Switch') {
                throw 'The restarted fixture did not keep its control path and AUMID.'
            }
            if ([IO.File]::Exists($commandPath) -or [IO.File]::Exists($statusPath)) {
                throw 'The restarted fixture can read a previous instance command or status.'
            }
            [Diagnostics.Process]::GetCurrentProcess()
        }
        try {
            foreach ($state in 'exit', 'paused') {
                Set-Content -LiteralPath $commandPath (ConvertTo-Json @{ token = 'old'; state = $state })
                Set-Content -LiteralPath $statusPath '{"token":"old"}'
                try {
                    $null = Start-PlaybackFixture 'Switch'
                    Write-Output "PASS Playback fixture restart clears stale $state commands without changing its AUMID"
                } catch { $failures.Add($_.Exception.Message) }
            }
        } finally {
            foreach ($process in $script:ownedProcesses) { $process.Dispose() }
            $fixtureRoot.Delete($true)
        }
    }

    & {
        $checkout = $testRoot.CreateSubdirectory('KuGou checkout')
        $scripts = $checkout.CreateSubdirectory('scripts')
        $temporary = $checkout.CreateSubdirectory('temporary')
        $evidence = Join-Path $checkout.FullName 'evidence'
        $manifest = Join-Path $evidence 'run.json'
        $runner = Join-Path $scripts.FullName 'Verify-Rifflo-KuGou.ps1'
        Copy-Item -LiteralPath (Join-Path $scriptDirectory 'Verify-Rifflo-KuGou.ps1') -Destination $runner
        Set-Content -LiteralPath (Join-Path $scripts.FullName 'dotnet.ps1') 'exit 0'
        $helpers = Join-Path $scripts.FullName 'Rifflo.Verification.Helpers.ps1'
        Copy-Item -LiteralPath (Join-Path $scriptDirectory 'Rifflo.Verification.Helpers.ps1') -Destination $helpers
        Add-Content -LiteralPath $helpers @'
function Resolve-VerificationFilePath($Path) { $Path }
function Test-VerificationShellElevated { $false }
function Assert-RiffloLaunchShell($Executable) { 'asInvoker' }
function Get-Command($Name) { [pscustomobject]@{ Source = Join-Path $PSScriptRoot 'dotnet.ps1' } }
function Invoke-VerificationSdk($Executable) { & $Executable @args }
function Get-Process {
    [CmdletBinding()] param($Name, $Id)
    if ($Name -eq 'KuGou') {
        [pscustomobject]@{ Id = 41; Path = 'KuGou.exe'; MainWindowHandle = 1; MainWindowTitle = '酷狗音乐'; StartTime = Get-Date }
    } elseif ($Id -eq $mockRun.release.Id -and !$mockRun.release.HasExited) { $mockRun.release }
}
function Invoke-PlaybackFixtureExecutable($Command, $ProcessId) {
    $global:LASTEXITCODE = 0
    if ($Command -eq '--integrity') {
        @{ sessionId = 1; userSid = 'same-user'; elevated = $false; integrityRid = 8192
           imagePath = if ($ProcessId -eq 42) { $script:exe } else { 'other.exe' } } | ConvertTo-Json
    }
}
function Start-Rifflo {
    $mockRun.directory = Split-Path -Parent $script:settingsPath
    $mockRun.release = [pscustomobject]@{ Id = 42; StartTime = Get-Date; HasExited = $false }
    $script:ownedProcesses.Add($mockRun.processHandle)
    $mockRun.release
}
function Stop-TestProcess($Process) { $mockRun.release.HasExited = $true }
function Wait-Observation($Description, $Observe, $Condition) {
    if ($mockRun.failDiagnostics) { throw 'Timed out waiting for isolated diagnostics.' }
}
function Get-CimInstance($ClassName) { [pscustomobject]@{ Caption = 'Windows'; BuildNumber = '26100'; OSArchitecture = '64-bit' } }
function Get-RiffloReleaseHashes($Executable) { [pscustomobject]@{ executable = 'exe-hash'; dll = 'dll-hash' } }
function Get-Item {
    [CmdletBinding()] param($LiteralPath, [switch]$Force)
    if ($LiteralPath -like '*.exe') { [pscustomobject]@{ VersionInfo = @{ ProductVersion = '1.0' } } }
    else { Microsoft.PowerShell.Management\Get-Item -LiteralPath $LiteralPath -Force:$Force }
}
function Save-Evidence($Name, $Value) {
    ConvertTo-Json -Depth 12 -InputObject $Value | Set-Content -LiteralPath (Join-Path $EvidenceDirectory $Name)
}
function Read-JsonSnapshot($Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json }
function Add-Assertion($Name, $Passed, $Detail) { $script:assertions.Add([pscustomobject]@{ passed = $Passed }) }
'@
        $mockRun = @{ failDiagnostics = $true; release = $null; directory = $null; processHandle = [Diagnostics.Process]::GetCurrentProcess() }
        $previousTemp = $env:TEMP
        $previousTmp = $env:TMP
        $env:TEMP = $env:TMP = $temporary.FullName
        try {
            $actual = try { & $runner -Phase Start -PublishDirectory $publishDirectory -EvidenceDirectory $evidence } catch { $_.Exception.Message }
            if ($actual -cne 'Timed out waiting for isolated diagnostics.' -or !$mockRun.release.HasExited -or
                (Test-Path -LiteralPath $mockRun.directory) -or (Test-Path -LiteralPath $manifest) -or
                !(Test-Path -LiteralPath (Join-Path $evidence 'start.error.json'))) {
                $failures.Add("Failed KuGou Start did not release its test instance and evidence directory. Observed: $actual")
            } else { Write-Output 'PASS Failed KuGou Start stops its test instance and keeps error evidence without a run manifest' }

            $mockRun.failDiagnostics = $false
            try {
                & $runner -Phase Start -PublishDirectory $publishDirectory -EvidenceDirectory $evidence
                if ($mockRun.release.HasExited -or !(Test-Path -LiteralPath $manifest)) {
                    throw 'A successful Start did not leave a usable run.'
                }
                & $runner -Phase Finish -PublishDirectory $publishDirectory -EvidenceDirectory $evidence
                if (!$mockRun.release.HasExited -or (Test-Path -LiteralPath $mockRun.directory)) {
                    throw 'Finish did not clean up the successful run.'
                }
                Write-Output 'PASS KuGou Start can retry the same evidence directory and Finish removes the new temporary files'
            } catch { $failures.Add($_.Exception.Message) }

            $lockPath = Join-Path $evidence '.phase.lock'
            $phaseLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
            try {
                foreach ($phase in 'Start', 'Finish') {
                    $phaseName = $phase.ToLowerInvariant()
                    $assertionsPath = Join-Path $evidence "$phaseName.assertions.json"
                    $errorPath = Join-Path $evidence "$phaseName.error.json"
                    [IO.File]::WriteAllText($assertionsPath, '[{"passed":true}]')
                    [IO.File]::WriteAllText($errorPath, '{"message":"owned by active phase"}')
                    $actual = try { & $runner -Phase $phase -PublishDirectory $publishDirectory -EvidenceDirectory $evidence }
                    catch { $_.Exception.Message }
                    if ($actual -notlike 'Another KuGou verification phase is using*' -or
                        [IO.File]::ReadAllText($assertionsPath) -cne '[{"passed":true}]' -or
                        ![IO.File]::Exists($errorPath) -or [IO.File]::ReadAllText($errorPath) -cne '{"message":"owned by active phase"}') {
                        $failures.Add("A concurrent KuGou $phase changed the active run evidence. Observed: $actual")
                    } else { Write-Output "PASS Concurrent KuGou $phase leaves evidence untouched" }
                }
            } finally { $phaseLock.Dispose() }

            $existingAssertions = Join-Path $evidence 'start.assertions.json'
            $existingError = Join-Path $evidence 'start.error.json'
            $actual = try { & $runner -Phase Start -PublishDirectory $publishDirectory -EvidenceDirectory $evidence }
            catch { $_.Exception.Message }
            if ($actual -cne 'Choose a new evidence directory for each run.' -or
                [IO.File]::ReadAllText($existingAssertions) -cne '[{"passed":true}]' -or
                [IO.File]::ReadAllText($existingError) -cne '{"message":"owned by active phase"}') {
                $failures.Add("KuGou Start changed evidence after refusing to reuse a run directory. Observed: $actual")
            } else { Write-Output 'PASS KuGou Start preserves a previous run when refusing directory reuse' }
        } finally {
            $env:TEMP = $previousTemp
            $env:TMP = $previousTmp
            $mockRun.processHandle.Dispose()
            $checkout.Delete($true)
        }
    }

    & {
        $checkout = $testRoot.CreateSubdirectory('TrackSwitch checkout')
        $scripts = $checkout.CreateSubdirectory('scripts')
        $temporary = $checkout.CreateSubdirectory('temporary')
        $fixture = $checkout.CreateSubdirectory('tests\Rifflo.PlaybackFixture\bin\Release\net10.0-windows10.0.26100.0')
        New-Item -ItemType File -Path (Join-Path $fixture.FullName 'Rifflo.PlaybackFixture.exe') | Out-Null
        $runner = Join-Path $scripts.FullName 'Verify-Rifflo-TrackSwitch.ps1'
        Copy-Item -LiteralPath (Join-Path $scriptDirectory 'Verify-Rifflo-TrackSwitch.ps1') -Destination $runner
        Set-Content -LiteralPath (Join-Path $scripts.FullName 'Rifflo.Verification.Helpers.ps1') @'
function Resolve-VerificationFilePath($Path) { $Path }
function Assert-RiffloLaunchShell($Executable) {
    if ($mockRun.failPreflight) { throw 'Release preflight failed.' }
    'asInvoker'
}
function Invoke-PlaybackFixtureExecutable($Probe, $Source, $Action, $SeekPosition) {
    $global:LASTEXITCODE = 0
    $mockRun.commands.Add($Action)
    if ($Action -eq 'play') {
        $mockRun.status = 'Playing'
        if (!$mockRun.complete) { throw 'Control failed after sending play.' }
    }
    if ($Action -eq 'next') { $mockRun.title = 'Next' }
    if ($Action -eq 'previous') { $mockRun.title = 'Original' }
    if ($Action -eq 'pause') {
        $mockRun.status = 'Paused'
        if ($mockRun.complete) {
            @{ title = 'Rifflo 桌面悬浮窗'; visible = $false
               stopwatchTimestamp = $commands[-1].stopwatchTimestamp + 2 * [Diagnostics.Stopwatch]::Frequency } |
                ConvertTo-Json -Compress | Add-Content -LiteralPath $windowsPath
        }
    }
    if ($Action -eq 'seek') {
        if ($mockRun.failRestore) { throw 'KuGou rejected the seek.' }
        $mockRun.seekPosition = [int]$SeekPosition
    }
    @{ status = $mockRun.status; title = $mockRun.title; isPlaybackPositionEnabled = $true; positionMs = 1234 } | ConvertTo-Json
}
function Start-Process {
    param($FilePath, $WorkingDirectory, $Environment, [switch]$PassThru)
    if ($mockRun.failStartup) { throw 'Isolated release failed to start.' }
    @{ kind = 'AppStarted'; stopwatchTimestamp = [Diagnostics.Stopwatch]::GetTimestamp() } |
        ConvertTo-Json -Compress | Set-Content -LiteralPath $Environment.RIFFLO_EVENT_TRACE
    [pscustomobject]@{ Id = 42 }
}
function Register-TestProcess($Process) { $Process }
function Start-PlaybackFixtureExecutable($Arguments) {
    @{ watchingPid = $Arguments[1] } | ConvertTo-Json -Compress | Set-Content -LiteralPath $Arguments[2].Trim('"')
    $watcher = [pscustomobject]@{ HasExited = $false }
    $watcher | Add-Member ScriptMethod WaitForExit { param($Timeout) $true }
    $watcher
}
function Wait-Observation($Description, $Observe, $Condition, $Seconds) {
    if (!$mockRun.complete -and $Description -eq 'Original release state') { throw 'Isolated release had no original track.' }
    $value = & $Observe
    if (!(& $Condition $value)) { throw "Unexpected observation: $Description" }
    $value
}
function Read-JsonSnapshot($Path) {
    $playing = $mockRun.status -eq 'Playing'
    [pscustomobject]@{ title = $mockRun.title; source = 'kugou'; state = $mockRun.status; visible = $playing
                       capturing = $playing; preview = $false; captureGeneration = 1; captureAttemptCount = 1 }
}
function Get-RiffloReleaseHashes($Executable) {
    if ($mockRun.timingLimit) { Test-InTransitionWindow 'fixture timing limit' $null 0 | Out-Null }
    [pscustomobject]@{ executable = 'exe-hash'; dll = 'dll-hash' }
}
function Add-Assertion($Name, $Passed, $Detail) { $script:assertions.Add([pscustomobject]@{ check = $Name; passed = $Passed }) }
function Save-Evidence($Name, $Value) {
    ConvertTo-Json -Depth 12 -InputObject $Value | Set-Content -LiteralPath (Join-Path $EvidenceDirectory $Name)
}
'@
        $previousTemp = $env:TEMP
        $previousTmp = $env:TMP
        $env:TEMP = $env:TMP = $temporary.FullName
        try {
            $alwaysWritten = @('commands.json', 'assertions.json', 'kugou-before.json')
            $running = $alwaysWritten + @('environment.json', 'windows.jsonl', 'release-events.jsonl')
            $results = $running + @('kugou-restored.json', 'restore-error.json', 'error.json', 'environment-limit.json')
            $evidence = $checkout.CreateSubdirectory('reused evidence')
            $unrelated = Join-Path $evidence.FullName 'notes.json'
            $history = Join-Path $evidence.CreateSubdirectory('history').FullName 'kugou-restored.json'
            Set-Content -LiteralPath $unrelated, $history '{"keep":true}'
            foreach ($case in @(
                @{ label = 'rejected preflight'; status = 'Playing'; preflightFails = $true
                   error = 'Release preflight failed.'; actions = ''; code = -1; written = $results }
                @{ label = 'unsupported initial state'; status = 'Stopped'
                   error = 'Cannot safely restore original KuGou status Stopped.'; actions = ''; code = 1; written = $alwaysWritten + 'error.json' }
                @{ label = 'failed isolated launch'; status = 'Paused'; startupFails = $true
                   error = 'Isolated release failed to start.'; actions = ''; code = 1; written = $alwaysWritten + 'error.json' }
                @{ label = 'failed isolated diagnostic wait'; status = 'Playing'
                   error = 'Isolated release had no original track.'; actions = ''; code = 1; written = $running + 'error.json' }
                @{ label = 'failed initial transport with successful recovery'; status = 'Paused'
                   error = 'Control failed after sending play.'; actions = 'play,seek,pause'; code = 1
                   written = $running + @('error.json', 'kugou-restored.json') }
                @{ label = 'failed initial transport with failed recovery'; status = 'Paused'; restoreFails = $true
                   error = 'Control failed after sending play.'; actions = 'play,seek'; code = 1
                   written = $running + @('error.json', 'restore-error.json') }
                @{ label = 'completed track-switch run'; status = 'Playing'; complete = $true
                   actions = 'next,previous,pause,play,seek'; code = 0; written = $running + 'kugou-restored.json' }
                @{ label = 'environment timing limit'; status = 'Playing'; complete = $true; timingLimit = $true
                   actions = 'next,previous,pause,play,seek'; code = 2; written = $running + @('kugou-restored.json', 'environment-limit.json') }
            )) {
                $mockRun = @{ status = $case.status; title = 'Original'; failPreflight = $case['preflightFails']
                              failStartup = $case['startupFails']; failRestore = $case['restoreFails']; complete = $case['complete']
                              timingLimit = $case['timingLimit']; seekPosition = $null; commands = [Collections.Generic.List[string]]::new() }
                foreach ($name in $results) { Set-Content -LiteralPath (Join-Path $evidence.FullName $name) '{"previousRun":true}' }
                $failureMessage = try {
                    & $runner -Mode Baseline -PublishDirectory $publishDirectory -EvidenceDirectory $evidence.FullName -SettingsClosed 3>$null
                    $code = $LASTEXITCODE
                    $errorPath = Join-Path $evidence.FullName 'error.json'
                    if (Test-Path -LiteralPath $errorPath) { (Get-Content -LiteralPath $errorPath -Raw | ConvertFrom-Json).message }
                } catch { $code = -1; $_.Exception.Message }
                $actions = ($mockRun.commands | Where-Object { $_ }) -join ','
                $expectedStatus = if ($case['restoreFails']) { 'Playing' } else { $case.status }
                $wrongFiles = @(foreach ($name in $results) {
                    $path = Join-Path $evidence.FullName $name
                    $present = Test-Path -LiteralPath $path
                    if ($present -ne ($name -in $case.written) -or
                        ($present -and ((Get-Content -LiteralPath $path -Raw).Contains('previousRun') -ne [bool]$case['preflightFails']))) { $name }
                })
                if ($code -ne $case.code -or $failureMessage -cne $case['error'] -or $actions -cne $case.actions -or $wrongFiles.Count -or
                    $mockRun.status -cne $expectedStatus -or ('kugou-restored.json' -in $case.written -and $code -ne -1 -and $mockRun.seekPosition -ne 1234)) {
                    $failures.Add("TrackSwitch mishandled $($case.label). Status $($mockRun.status), actions [$actions], exit $code, message '$failureMessage', stale or missing files [$($wrongFiles -join ', ')].")
                } else { Write-Output "PASS TrackSwitch reports only the results of $($case.label) and preserves the expected playback state" }
                if ((Get-Content -LiteralPath $unrelated) -cne '{"keep":true}' -or (Get-Content -LiteralPath $history) -cne '{"keep":true}') {
                    $failures.Add("TrackSwitch changed unrelated evidence during $($case.label).")
                }
            }
        } finally {
            $env:TEMP = $previousTemp
            $env:TMP = $previousTmp
            $checkout.Delete($true)
        }
    }

    & {
        $edgeScript = Join-Path $scriptDirectory 'Verify-Rifflo-EdgeSharedTree.ps1'
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($edgeScript, [ref]$null, [ref]$null)
        $trial = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.TryStatementAst] }, $false)
        $cleanup = [scriptblock]::Create('& ' + $trial.Finally.Extent.Text)
        $script:ownedProcesses = @()
        $script:assertions = [Collections.Generic.List[object]]::new()
        function Save-Evidence($Name, $Data) { }
        foreach ($KeepTemporaryFiles in $false, $true) {
            $resources = [IO.Directory]::CreateTempSubdirectory('RiffloVerification-')
            $script:tempDir = $resources.FullName
            try {
                & $cleanup
                if ([IO.Directory]::Exists($resources.FullName) -ne $KeepTemporaryFiles) {
                    $failures.Add("Expected EdgeSharedTree temporary-files retention to be $KeepTemporaryFiles.")
                } else { Write-Output "PASS EdgeSharedTree honors retention set to $KeepTemporaryFiles" }
            } finally {
                if ([IO.Directory]::Exists($resources.FullName)) { $resources.Delete() }
            }
        }

        $evidenceCheck = $testRoot.CreateSubdirectory('Edge environment checks')
        try {
            $raw = Join-Path $evidenceCheck.FullName 'probe.jsonl'
            $readiness = $trial.Body.Statements | Where-Object { $_.Extent.Text -like "*Wait-Observation 'process-tree probe packets arrive'*" }
            $waitForCurrentProbe = [scriptblock]::Create($readiness.Extent.Text)
            & {
                $browser = @{ Id = 2 }
                $probeStartedAt = 10
                function Wait-Observation($Description, $Observe, $Condition, $Seconds) {
                    $value = & $Observe
                    if ($null -ne $value -and (& $Condition $value)) { $mockProbe.ready = $true }
                }
                foreach ($case in @(
                    @{ label = 'stale packets from a reused PID'; root = 2; stamp = 9; exited = $false; expected = 'waiting' }
                    @{ label = 'fresh packets for another browser'; root = 3; stamp = 11; exited = $false; expected = 'waiting' }
                    @{ label = 'fresh packets from the current browser'; root = 2; stamp = 11; exited = $false; expected = 'ready' }
                    @{ label = 'a failed probe'; root = 2; stamp = 11; exited = $true; expected = 'The browser-tree audio probe exited with code 7.' }
                )) {
                    $probe = @{ HasExited = $case.exited; ExitCode = 7 }
                    $mockProbe = @{ ready = $false }
                    @{ rootPid = $case.root; stopwatchTimestamp = $case.stamp; packets = 2; lowAmplitude = 0.01 } |
                        ConvertTo-Json -Compress | Set-Content -LiteralPath $raw
                    $result = try { & $waitForCurrentProbe; if ($mockProbe.ready) { 'ready' } else { 'waiting' } }
                        catch { $_.Exception.Message }
                    if ($result -cne $case.expected) {
                        $failures.Add("EdgeSharedTree mishandled $($case.label). Observed: $result")
                    } else { Write-Output "PASS EdgeSharedTree uses current probe readiness with $($case.label)" }
                }
            }
            1..30 | ForEach-Object {
                @{ stopwatchTimestamp = $_; stopwatchFrequency = [Diagnostics.Stopwatch]::Frequency
                   lowAmplitude = 0.01; highAmplitude = 0.02 } | ConvertTo-Json -Compress
            } | Set-Content -LiteralPath $raw
            $runner = Join-Path $evidenceCheck.FullName 'Check-Environment.ps1'
            $lastPhase = $trial.Body.Statements | Where-Object { $_.Extent.Text -ceq "Read-Phase 'competitor-closed' `$lowPage `$null" }
            $checks = $trial.Body.Statements | Where-Object { $_.Extent.StartLineNumber -gt $lastPhase.Extent.EndLineNumber }
            $setup = @'
param($samples, $raw, $mockEvidence, $probeExitCode)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$selected = @{ sourceAppUserModelId = 'low' }
$script:rifflo = @{ Id = 1 }
$browser = @{ Id = 2 }
$probe = @{ HasExited = $probeExitCode -ne 0; ExitCode = $probeExitCode }
$transitionSamples = @()
$script:assertions = [Collections.Generic.List[object]]::new()
function Wait-Diagnostics { throw 'Rifflo did not restore live capture.' }
function Save-Evidence($Name, $Value) { $mockEvidence[$Name] = $Value }
function Add-Assertion($Name, $Passed, $Detail) { $script:assertions.Add(@{ passed = $Passed }) }
'@
            Set-Content -LiteralPath $runner -Value ($setup + "`n" + ($checks.Extent.Text -join "`n"))
            foreach ($case in @(
                @{ label = 'missing distinct sessions'; distinct = $false; probeExit = 0; expected = 'exit 2'; environmental = $true }
                @{ label = 'distinct sessions'; distinct = $true; probeExit = 0; expected = 'Rifflo did not restore live capture.'; environmental = $false }
                @{ label = 'probe failure'; distinct = $false; probeExit = 7; expected = 'The browser-tree audio probe exited with code 7.'; environmental = $false }
            )) {
                $mockEvidence = @{}
                $sessions = @(
                    [pscustomobject]@{ status = 'Playing'; sourceAppUserModelId = 'low'; title = 'Rifflo Edge 200 Hz' }
                    [pscustomobject]@{ status = 'Playing'; sourceAppUserModelId = if ($case.distinct) { 'high' } else { 'low' }; title = 'Rifflo Edge 6000 Hz' }
                )
                $samples = @(foreach ($index in 1, 10, 20, 30) {
                    [pscustomobject]@{
                        phase = if ($index -lt 20) { 'both-playing' } else { 'both-playing-again' }
                        stopwatchTimestamp = $index; lowPage = @{ time = $index }; highPage = @{ time = $index }; gsm = $sessions
                        rifflo = [pscustomobject]@{ source = 'low'; title = 'Rifflo Edge 200 Hz'; spectrumMode = 'AutomaticPreset'
                            spectrumReason = 'AmbiguousSource'; captureRunning = $false; competingAudioSources = @('high') }
                    }
                })
                $actual = try { & $runner $samples $raw $mockEvidence $case.probeExit 3>$null | Out-Null; "exit $LASTEXITCODE" }
                    catch { $_.Exception.Message }
                if ($actual -cne $case.expected -or $mockEvidence.ContainsKey('environment-limit.json') -ne $case.environmental) {
                    $failures.Add("EdgeSharedTree with $($case.label) should report '$($case.expected)'. Observed: $actual")
                } else { Write-Output "PASS EdgeSharedTree with $($case.label) reports $($case.expected)" }
            }
        } finally { $evidenceCheck.Delete($true) }
    }

    . (Join-Path $scriptDirectory 'Rifflo.Verification.Broadcast.ps1')
    . (Join-Path $scriptDirectory 'Rifflo.Verification.Appearance.ps1')
    $script:diagPath = Join-Path $testRoot.FullName 'broadcast-diagnostics.json'
    function Invoke-RiffloTray($Label) { }
    function Start-Rifflo { $script:rifflo }
    function Get-ReadyAppearanceSettings { 'settings ready' }
    foreach ($exitCode in 0, 7) {
        $script:rifflo = [pscustomobject]@{ ExitCode = $exitCode }
        $script:rifflo | Add-Member ScriptMethod WaitForExit { param($Timeout) $true }
        Set-Content -LiteralPath $script:diagPath '{}'
        $shutdown = try { Stop-BroadcastInstance; 'shutdown succeeded' } catch { $_.Exception.Message }
        $diagnosticsRemain = Test-Path -LiteralPath $script:diagPath
        Remove-Item -LiteralPath $script:diagPath -ErrorAction SilentlyContinue
        $activation = try { Open-AppearanceSettings } catch { $_.Exception.Message }
        if ($exitCode -eq 0) {
            if ($shutdown -cne 'shutdown succeeded' -or $diagnosticsRemain -or $activation -cne 'settings ready') {
                $failures.Add('Broadcast and Appearance failed to accept exit code 0.')
            } else { Write-Output 'PASS Broadcast and Appearance accept a normal process exit' }
        } elseif ($shutdown -notmatch 'exit code 7' -or !$diagnosticsRemain -or $activation -notmatch 'exit code 7') {
            $failures.Add("Broadcast and Appearance accepted a nonzero exit or lost diagnostics. Shutdown: $shutdown. Activation: $activation.")
        } else { Write-Output 'PASS Broadcast and Appearance reject a nonzero process exit' }
    }
    $script:rifflo = [pscustomobject]@{}
    $script:rifflo | Add-Member ScriptMethod WaitForExit { param($Timeout) $false }
    $shutdownTimeout = try { Stop-BroadcastInstance } catch { $_.Exception.Message }
    $activationTimeout = try { Open-AppearanceSettings } catch { $_.Exception.Message }
    if ($shutdownTimeout -cne 'The test process did not exit through its tray menu.' -or
        $activationTimeout -cne 'The settings activation should exit after waking the existing instance.') {
        $failures.Add("Broadcast and Appearance failed to report a timeout. Shutdown: $shutdownTimeout. Activation: $activationTimeout.")
    } else { Write-Output 'PASS Broadcast and Appearance report a timeout before reading the exit code' }
    if ($failures.Count) { throw ($failures -join "`n") }
} finally {
    $testRoot.Delete()
}
