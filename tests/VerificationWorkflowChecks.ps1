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
        Set-Content -LiteralPath (Join-Path $scripts.FullName 'Rifflo.Verification.Helpers.ps1') @'
function Resolve-VerificationFilePath($Path) { $Path }
function Test-VerificationShellElevated { $false }
function Assert-RiffloLaunchShell($Executable) { 'asInvoker' }
function Get-Command($Name) { [pscustomobject]@{ Source = Join-Path $PSScriptRoot 'dotnet.ps1' } }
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
        } finally {
            $env:TEMP = $previousTemp
            $env:TMP = $previousTmp
            $mockRun.processHandle.Dispose()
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
            1..30 | ForEach-Object {
                @{ stopwatchTimestamp = $_; stopwatchFrequency = [Diagnostics.Stopwatch]::Frequency
                   lowAmplitude = 0.01; highAmplitude = 0.02 } | ConvertTo-Json -Compress
            } | Set-Content -LiteralPath $raw
            $runner = Join-Path $evidenceCheck.FullName 'Check-Environment.ps1'
            $lastPhase = $trial.Body.Statements | Where-Object { $_.Extent.Text -ceq "Read-Phase 'competitor-closed' `$lowPage `$null" }
            $checks = $trial.Body.Statements | Where-Object { $_.Extent.StartLineNumber -gt $lastPhase.Extent.EndLineNumber }
            $setup = @'
param($samples, $raw, $mockEvidence)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$selected = @{ sourceAppUserModelId = 'low' }
$script:rifflo = @{ Id = 1 }
$browser = @{ Id = 2 }
$transitionSamples = @()
$script:assertions = [Collections.Generic.List[object]]::new()
function Wait-Diagnostics { throw 'Rifflo did not restore live capture.' }
function Save-Evidence($Name, $Value) { $mockEvidence[$Name] = $Value }
function Add-Assertion($Name, $Passed, $Detail) { $script:assertions.Add(@{ passed = $Passed }) }
'@
            Set-Content -LiteralPath $runner -Value ($setup + "`n" + ($checks.Extent.Text -join "`n"))
            foreach ($distinct in $false, $true) {
                $mockEvidence = @{}
                $sessions = @(
                    [pscustomobject]@{ status = 'Playing'; sourceAppUserModelId = 'low'; title = 'Rifflo Edge 200 Hz' }
                    [pscustomobject]@{ status = 'Playing'; sourceAppUserModelId = if ($distinct) { 'high' } else { 'low' }; title = 'Rifflo Edge 6000 Hz' }
                )
                $samples = @(foreach ($index in 1, 10, 20, 30) {
                    [pscustomobject]@{
                        phase = if ($index -lt 20) { 'both-playing' } else { 'both-playing-again' }
                        stopwatchTimestamp = $index; lowPage = @{ time = $index }; highPage = @{ time = $index }; gsm = $sessions
                        rifflo = [pscustomobject]@{ source = 'low'; title = 'Rifflo Edge 200 Hz'; spectrumMode = 'AutomaticPreset'
                            spectrumReason = 'AmbiguousSource'; captureRunning = $false; competingAudioSources = @('high') }
                    }
                })
                $actual = try { & $runner $samples $raw $mockEvidence 3>$null | Out-Null; "exit $LASTEXITCODE" } catch { $_.Exception.Message }
                $expected = if ($distinct) { 'Rifflo did not restore live capture.' } else { 'exit 2' }
                if ($actual -cne $expected -or $mockEvidence.ContainsKey('environment-limit.json') -eq $distinct) {
                    $failures.Add("EdgeSharedTree with distinct sessions set to $distinct should report '$expected'. Observed: $actual")
                } else { Write-Output "PASS EdgeSharedTree with distinct sessions set to $distinct reports $expected" }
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
