#requires -Version 7.4

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptDirectory = Join-Path $PSScriptRoot '..\scripts'
. (Join-Path $scriptDirectory 'Rifflo.Verification.Helpers.ps1')

$testRoot = [IO.Directory]::CreateTempSubdirectory('Rifflo Verification Paths ')
Push-Location -LiteralPath $testRoot.FullName
try {
    $expectedExecutable = Join-Path $testRoot.FullName 'release package\Rifflo.exe'
    $preflightError = try {
        & (Join-Path $scriptDirectory 'Verify-Rifflo.ps1') -Mode Broadcast -PublishDirectory '.\release package'
    } catch {
        $_.Exception.Message
    }
    if ($preflightError -cne "Release executable not found at $expectedExecutable.") {
        throw "Release preflight did not resolve from PowerShell's location. Observed error: $preflightError"
    }
    Write-Output 'PASS Release preflight resolves a relative publish path after changing location'

    $expectedEvidence = Join-Path $testRoot.FullName 'check results\run one'
    $cases = @(
        @{ Label = 'Current directory'; Path = '.'; Expected = $testRoot.FullName }
        @{ Label = 'New nested evidence directory'; Path = '.\check results\run one'; Expected = $expectedEvidence }
        @{ Label = 'Absolute evidence directory'; Path = $expectedEvidence; Expected = $expectedEvidence }
        @{ Label = 'Provider-qualified evidence directory'; Path = "FileSystem::$expectedEvidence"; Expected = $expectedEvidence }
    )
    foreach ($case in $cases) {
        $actual = Resolve-VerificationFilePath $case.Path
        if ($actual -cne $case.Expected) {
            throw "$($case.Label) resolved to '$actual', expected '$($case.Expected)'."
        }
        Write-Output "PASS $($case.Label) resolves with spaces"
    }

    $sdkProbe = Join-Path $testRoot.FullName 'SDK probe.ps1'
    Set-Content -LiteralPath $sdkProbe @'
[pscustomobject]@{ location = (Get-Location).Path; arguments = @($args) }
exit 13
'@
    try {
        $sdkResult = Invoke-VerificationSdk $sdkProbe build 'project with spaces.csproj' --nologo
        $expectedRepo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
        if ($sdkResult.location -cne $expectedRepo -or ($sdkResult.arguments -join '|') -cne 'build|project with spaces.csproj|--nologo' -or
            $LASTEXITCODE -ne 13 -or (Get-Location).Path -cne $testRoot.FullName) {
            throw 'The SDK invocation must select the repository, retain its arguments and exit code, and restore the caller location.'
        }
        Write-Output 'PASS SDK invocation runs from the repository and preserves the caller arguments, exit code and location'
    } finally { [IO.File]::Delete($sdkProbe) }
} finally {
    Pop-Location
    $testRoot.Delete()
}

if ($IsWindows) {
    $checkoutRoot = [IO.Directory]::CreateTempSubdirectory('Rifflo Verification Checkout ')
    try {
        $checkout = $checkoutRoot.CreateSubdirectory('[verification checkout]')
        $checkoutScripts = $checkout.CreateSubdirectory('scripts').FullName
        $entryPoints = @(
            @{ Name = 'Verify-Rifflo.ps1'; Extra = @{} }
            @{ Name = 'Verify-Rifflo-Animation.ps1'; Extra = @{} }
            @{ Name = 'Verify-Rifflo-KuGou.ps1'; Extra = @{ Phase = 'Start' } }
            @{ Name = 'Verify-Rifflo-TrackSwitch.ps1'; Extra = @{} }
        )
        foreach ($file in @('Rifflo.Verification.Helpers.ps1') + $entryPoints.Name) {
            Copy-Item -LiteralPath (Join-Path $scriptDirectory $file) -Destination $checkoutScripts
        }
        $publishDir = Join-Path $checkout.FullName 'missing release'
        $evidenceDir = Join-Path $checkout.FullName 'evidence'
        $expected = "Release executable not found at $(Join-Path $publishDir 'Rifflo.exe')."
        $failures = [Collections.Generic.List[string]]::new()
        foreach ($entry in $entryPoints) {
            $extra = $entry.Extra
            $actual = try {
                & (Join-Path $checkoutScripts $entry.Name) -PublishDirectory $publishDir -EvidenceDirectory $evidenceDir @extra
            } catch { $_.Exception.Message }
            if ($actual -cne $expected) {
                $failures.Add("$($entry.Name) failed to resolve its checkout. Observed: $actual")
            } else { Write-Output "PASS $($entry.Name) resolves a checkout with brackets" }
        }

        & {
            $ast = [System.Management.Automation.Language.Parser]::ParseFile(
                (Join-Path $scriptDirectory 'Verify-Rifflo-EdgeAttribution.ps1'), [ref]$null, [ref]$null)
            $definition = $ast.Find({
                param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-Trial'
            }, $false)
            . ([scriptblock]::Create($definition.Extent.Text))
            $run = $checkout.CreateSubdirectory('Edge results [sample]').FullName
            $testRoot = $checkout.FullName
            $stamp = 'stamp'
            $Volume = 0.05
            $marker = 'test'
            $edge = 'fixture Edge'
            $originalLocation = (Get-Location).Path
            $launchLocation = Join-Path $run 'A-1'
            function Get-Process { }
            function Close-Owned($Process) { }
            function Start-Owned($Application, $Arguments) {
                if ((Get-Location).Path -cne $launchLocation) { throw 'Wrong launch directory.' }
                throw 'Reached the isolated browser launch.'
            }
            $actual = try { Invoke-Trial 'A' 1 1234 } catch { $_.Exception.Message }
            if ($actual -cne 'Reached the isolated browser launch.' -or (Get-Location).Path -cne $originalLocation) {
                $failures.Add("EdgeAttribution failed to enter and restore a directory with brackets. Observed: $actual")
            } else { Write-Output 'PASS EdgeAttribution enters and restores a directory with brackets' }
        }
        if ($failures.Count) { throw ($failures -join "`n") }
    } finally {
        $checkoutRoot.Delete($true)
    }

    $trayRoot = [IO.Directory]::CreateTempSubdirectory('Rifflo Verification Tray ')
    $aliasDirectory = $null
    try {
        $explicit = @(Get-RiffloTrayNames 'Explicit tray label')
        if ($explicit.Count -ne 1 -or $explicit[0] -cne 'Explicit tray label' -or $null -ne $script:verificationInstanceIdentity) {
            throw 'An explicit tray label must bypass profile identity resolution.'
        }
        Write-Output 'PASS Explicit tray label bypasses profile resolution'

        $physicalDirectory = $trayRoot.CreateSubdirectory('actual profile')
        $aliasDirectory = New-Item -ItemType Junction -Path (Join-Path $trayRoot.FullName 'profile alias') -Target $physicalDirectory.FullName
        $script:tempDir = $trayRoot.FullName
        $script:settingsPath = Join-Path $physicalDirectory.FullName 'settings.json'
        $directNames = @(Get-RiffloTrayNames)

        $script:settingsPath = Join-Path $aliasDirectory.FullName 'settings.json'
        $aliasNames = @(Get-RiffloTrayNames)
        $aliasHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($script:settingsPath.ToUpperInvariant())))
        $oldAliasName = 'Rifflo (' + $aliasHash.Substring(0, 8) + ')'
        if ($aliasNames.Count -ne 2 -or $aliasNames[0] -cne $directNames[0] -or $aliasNames[1] -cne $oldAliasName) {
            throw 'A profile junction must search the canonical label first and the legacy label second.'
        }
        Write-Output 'PASS Direct and aliased profiles prefer the same tray label and retain a legacy alias fallback'

        $cached = $script:verificationInstanceIdentity
        $repeatedNames = @(Get-RiffloTrayNames)
        if (![object]::ReferenceEquals($cached, $script:verificationInstanceIdentity) -or
            ($repeatedNames -join '\n') -cne ($aliasNames -join '\n')) {
            throw 'Repeated tray lookup rebuilt the unchanged profile identity.'
        }
        Write-Output 'PASS Repeated tray lookup reuses the resolved profile identity'
    } finally {
        if ($null -ne $aliasDirectory) { $aliasDirectory.Delete() }
        $trayRoot.Delete($true)
    }
}
