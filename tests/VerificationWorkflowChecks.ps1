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
