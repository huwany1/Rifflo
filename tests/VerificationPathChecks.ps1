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
} finally {
    Pop-Location
    $testRoot.Delete()
}

if ($IsWindows) {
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
