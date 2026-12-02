#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$PublishDirectory = (Join-Path $PSScriptRoot '..\artifacts\publish\win-x64'),
    [string]$EvidenceDirectory = (Join-Path $PSScriptRoot '..\artifacts\acceptance\edge-audio-attribution'),
    [string]$PlaywrightCli = 'playwright-cli',
    [ValidateSet('A', 'B', 'C')]
    [string[]]$Variant = @('A', 'B', 'C'),
    [ValidateRange(1, 10)]
    [int]$Repeats = 3,
    [ValidateRange(0.01, 0.3)]
    [double]$Volume = 0.04,
    [switch]$IdentityOnly,
    [switch]$SetTestWindowAppId
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Rifflo.Verification.Helpers.ps1')
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$dotnet = Join-Path $repo '.tools\dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet).Source }
$fixtureDll = Join-Path $repo 'tests\Rifflo.PlaybackFixture\bin\Release\net10.0-windows10.0.26100.0\Rifflo.PlaybackFixture.dll'
$edge = Join-Path ${env:ProgramFiles(x86)} 'Microsoft\Edge\Application\msedge.exe'
$exe = Join-Path (Resolve-VerificationFilePath $PublishDirectory) 'Rifflo.exe'
if (!$IdentityOnly -and !(Test-Path -LiteralPath $exe)) { throw "Missing diagnostic build at $exe" }
if (!(Test-Path -LiteralPath $fixtureDll)) { throw 'Build tests\Rifflo.PlaybackFixture in Release before running this experiment.' }
$null = Get-Command $PlaywrightCli
$node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
$EvidenceDirectory = Resolve-VerificationFilePath $EvidenceDirectory
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$run = Join-Path $EvidenceDirectory $stamp
$tokens = Join-Path $run 'tools'
$assets = Join-Path $run 'assets'
New-Item -ItemType Directory -Path $run,$tokens,$assets -Force | Out-Null
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('Rifflo-EdgeAttribution-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
$marker = 'Rifflo Edge Attribution ' + $stamp

function Write-Record([string]$Path, $Value) {
    ConvertTo-Json -InputObject $Value -Depth 26 | Set-Content -LiteralPath $Path -Encoding utf8NoBOM
}

function Run-Playwright([string]$Log, [string[]]$Arguments) {
    $lines = & $PlaywrightCli @Arguments 2>&1
    $lines | Set-Content -LiteralPath $Log -Encoding utf8NoBOM
    if ($LASTEXITCODE -ne 0) { throw "Playwright failed. See $Log" }
    return ($lines -join "`n")
}

function Run-Fixture([string[]]$Arguments) {
    $raw = & $dotnet $fixtureDll @Arguments
    if ($LASTEXITCODE -ne 0) { throw "The playback fixture failed: $($Arguments[0])" }
    return ($raw -join "`n") | ConvertFrom-Json
}

function Read-Media {
    $raw = Run-Fixture @('--sessions')
    [pscustomobject]@{
        current = $raw.current
        sessions = @($raw.sessions | ForEach-Object {
            [pscustomobject]@{
                source = $_.sourceAppUserModelId
                state = $_.status
                trialTitle = if ($_.title -like "$marker*") { $_.title } else { $null }
            }
        })
    }
}

function Read-EdgeTree([int[]]$Roots) {
    $rows = @(Get-CimInstance Win32_Process -Filter "Name = 'msedge.exe'")
    $owned = [Collections.Generic.HashSet[int]]::new()
    foreach ($root in $Roots) { $null = $owned.Add($root) }
    do {
        $prior = $owned.Count
        foreach ($row in $rows) {
            if ($owned.Contains([int]$row.ParentProcessId)) { $null = $owned.Add([int]$row.ProcessId) }
        }
    } while ($prior -ne $owned.Count)
    return @($rows | ForEach-Object {
        $ownedProcess = $owned.Contains([int]$_.ProcessId)
        [pscustomobject]@{
            pid = $_.ProcessId
            parentPid = $_.ParentProcessId
            created = if ($_.CreationDate) { $_.CreationDate.ToString('O') }
            testProcess = $ownedProcess
            processType = if ($ownedProcess) {
                if ($_.CommandLine -match '--type=([^\s]+)') { $Matches[1] } else { 'browser' }
            } else { $null }
        }
    })
}

function Read-Window([int]$ProcessId) {
    if ($ProcessId -le 0 -or !(Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) { return $null }
    try { Run-Fixture @('--window-aumid', [string]$ProcessId) } catch { return $null }
}

function Set-OwnedWindowAppId($Window, [int]$ExpectedPid) {
    $rechecked = Read-Window $ExpectedPid
    if ($null -eq $rechecked -or $Window.window -eq 0 -or $rechecked.window -ne $Window.window) {
        throw 'The new test browser main window could not be reidentified.'
    }
    $fixture = [Reflection.Assembly]::LoadFrom($fixtureDll)
    $helper = $fixture.GetType('WindowIdentity', $true)
    $setter = $helper.GetMethod('Set', [Reflection.BindingFlags]'Static,Public,NonPublic')
    $null = $setter.Invoke($null, @([IntPtr]::new([int64]$Window.window), 'MSEdge'))
}

function Start-Owned([string]$FileName, [string[]]$Arguments, [hashtable]$Environment = @{}) {
    $info = [Diagnostics.ProcessStartInfo]::new($FileName)
    $info.WorkingDirectory = Split-Path -Parent $FileName
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    foreach ($name in $Environment.Keys) { $info.Environment[$name] = $Environment[$name] }
    return [Diagnostics.Process]::Start($info)
}

function Close-Owned([Diagnostics.Process]$Process) {
    if ($null -ne $Process -and !$Process.HasExited) {
        $Process.Kill($true)
        $null = $Process.WaitForExit(5000)
    }
}

function Write-Step([string]$Name, [string]$Code) {
    $path = Join-Path $tokens "$Name.js"
    Set-Content -LiteralPath $path -Value $Code -Encoding utf8NoBOM
    return $path
}

$cdpProbe = Write-Step 'cdp-process-info' @'
async (page) => {
  const session = await page.context().browser().newBrowserCDPSession();
  const { processInfo } = await session.send('SystemInfo.getProcessInfo');
  let flags;
  try {
    const { arguments: items } = await session.send('Browser.getBrowserCommandLine');
    flags = items.filter(item => item === '--mute-audio' || item.startsWith('--headless') || item.startsWith('--disable-features=') || item.startsWith('--enable-features='));
  } catch { flags = null; }
  await session.detach();
  return { browserPid: processInfo.find(item => item.type === 'browser')?.id, flags };
}
'@
$lowStep = Write-Step 'play-low' "async (page) => await page.getByRole('button', { name: 'Play 200 Hz', exact: true }).click()"
$highStep = Write-Step 'play-high' "async (page) => await page.getByRole('button', { name: 'Play 6000 Hz', exact: true }).click()"
$stopStep = Write-Step 'stop' "async (page) => await page.getByRole('button', { name: 'Stop playback', exact: true }).click()"
$audioState = Write-Step 'audio-state' @'
async (page) => await page.evaluate(() => {
  const audio = document.querySelector('audio');
  return { currentTime: audio.currentTime, duration: audio.duration, paused: audio.paused, muted: audio.muted,
    volume: audio.volume, mediaPlaybackState: navigator.mediaSession.playbackState, error: document.body.dataset.error ?? null };
})
'@

function Read-TrackSamples([string]$DiagnosticPath, [string]$Title) {
    $samples = [Collections.Generic.List[object]]::new()
    $until = [Diagnostics.Stopwatch]::StartNew()
    do {
        $sample = Read-JsonSnapshot $DiagnosticPath
        if ($null -ne $sample -and $sample.title -eq $Title -and ($samples.Count -eq 0 -or $sample.stopwatchTimestamp -gt $samples[-1].stopwatchTimestamp)) {
            $samples.Add($sample)
        }
        Start-Sleep -Milliseconds 160
    } while ($until.ElapsedMilliseconds -lt 4700)
    return $samples.ToArray()
}

function Get-TrackSummary($Samples, [int]$TestPid, [int[]]$OwnedPids, [int[]]$OtherEdgePids) {
    if (!$Samples.Count) { return $null }
    $last = $Samples[-1]
    $match = $last.audioMatch
    $proof = if ($match -and $match.PSObject.Properties['ownershipEvidence']) { $match.ownershipEvidence }
    $exactCandidate = if ($proof) { $proof.selectedExactRoot }
    $targetId = if ($match) { $match.targetProcessId }
    $rootId = if ($match -and $match.approved -and $match.recording) { $match.instanceProcessId }
    $result = [ordered]@{
        source = $last.source
        mode = $last.spectrumMode
        match = if ($match) { $match.reason }
        captureReason = $last.captureReason
        captureRunning = $last.captureRunning
        packetDelta = $last.packetCount - $Samples[0].packetCount
        fftDelta = $last.fftCount - $Samples[0].fftCount
        matchCount = $last.matchAttemptCount
        captureCount = $last.captureAttemptCount
        targetPid = $targetId
        rootPid = $rootId
        rootClass = if ($rootId -eq $TestPid) { 'test-browser' } elseif ($rootId -in $OwnedPids) { 'test-descendant' } elseif ($rootId -in $OtherEdgePids) { 'pre-existing-edge' } elseif ($rootId) { 'outside-test-tree' } else { 'none' }
        exactCandidatePid = if ($exactCandidate) { $exactCandidate.processId }
        endpointPids = if ($match) { @($match.sessions | ForEach-Object { $_.processId }) } else { @() }
        latestBands = $last.bands
    }
    return [pscustomobject]$result
}

function Invoke-Trial([string]$Kind, [int]$Repetition, [int]$Port) {
    $trial = "$Kind-$Repetition"
    $dir = Join-Path $run $trial
    $null = New-Item -ItemType Directory -Path $dir
    $profile = Join-Path $testRoot $trial
    $session = '-s=rifflo-edge-attribution-' + $stamp + '-' + $trial
    $volumeText = $Volume.ToString([Globalization.CultureInfo]::InvariantCulture)
    $title = "$marker $trial"
    $url = "http://127.0.0.1:$Port/player.html?trial=$([uri]::EscapeDataString($title))&volume=$volumeText"
    $diagnostic = Join-Path $dir 'rifflo.json'
    $settingsFile = Join-Path $dir 'rifflo-settings.json'
    $browser = $null
    $rifflo = $null
    $knownBrowser = $false
    $testPid = 0
    $edgeBefore = @(Get-Process -Name msedge -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
    $results = [Collections.Generic.List[object]]::new()
    Push-Location -LiteralPath $dir
    try {
        if ($Kind -eq 'B') {
            $openArguments = @($session, 'open', 'about:blank', '--browser', 'msedge', '--headed', '--idle-timeout', '90000')
            Run-Playwright 'browser-open.log' $openArguments | Out-Null
            $knownBrowser = $true
            $navigation = Join-Path $dir 'navigate.js'
            $encodedUrl = ConvertTo-Json -InputObject $url -Compress
            Set-Content -LiteralPath $navigation -Value "async (page) => await page.goto($encodedUrl)" -Encoding utf8NoBOM
            Run-Playwright 'browser-navigate.log' @($session, 'run-code', '--filename', $navigation) | Out-Null
        } else {
            $flags = @("--user-data-dir=$profile", '--no-first-run', '--disable-background-mode', '--no-default-browser-check', '--remote-debugging-port=0', '--remote-debugging-address=127.0.0.1', '--start-minimized')
            $flags += if ($Kind -eq 'C') { "--app=$url" } else { '--new-window', $url }
            $browser = Start-Owned $edge $flags
            $portFile = Join-Path $profile 'DevToolsActivePort'
            $debugPort = Wait-Observation 'test Edge local CDP port' {
                if (Test-Path -LiteralPath $portFile) { Get-Content -LiteralPath $portFile -TotalCount 1 }
            } { param($v) $v -match '^\d+$' } 12
            Run-Playwright 'browser-open.log' @($session, 'attach', '--cdp', "http://127.0.0.1:$debugPort", '--idle-timeout', '90000') | Out-Null
        }
        $knownBrowser = $true
        $browserInfo = (Run-Playwright 'test-browser-cdp.json' @($session, '--raw', 'run-code', '--filename', $cdpProbe)) | ConvertFrom-Json
        $testPid = [int]$browserInfo.browserPid
        if (!$testPid -or $testPid -in $edgeBefore) { throw 'The requested browser could not be verified as a new process.' }
        $testWindow = Wait-Observation 'window in new Edge browser' { Read-Window $testPid } { param($v) $v.window -ne 0 } 10
        Write-Record 'test-window-before.json' $testWindow
        $initialTree = @(Read-EdgeTree @($testPid))
        Write-Record 'process-tree-before.json' $initialTree
        $otherWindows = @($initialTree | Where-Object { !$_.testProcess -and $_.parentPid -notin $initialTree.pid } | ForEach-Object {
            $window = Read-Window $_.pid
            if ($window -and $window.aumid -eq 'MSEdge') { $window }
        })
        Write-Record 'other-exact-msedge-main-windows.json' $otherWindows

        if ($SetTestWindowAppId) {
            if ($Kind -ne 'B') { throw '-SetTestWindowAppId targets the newly launched test Playwright window only.' }
            Set-OwnedWindowAppId $testWindow $testPid
            $testWindow = Read-Window $testPid
            if ($testWindow.aumid -ne 'MSEdge') { throw 'The test window AUMID did not read back as MSEdge.' }
            Write-Record 'test-window-after.json' $testWindow
        }
        if ($IdentityOnly) { return [pscustomobject]@{ trial = $trial; browserPid = $testPid; window = $testWindow; otherExactMainWindows = $otherWindows } }

        foreach ($frequency in @('200', '6000')) {
            $step = if ($frequency -eq '200') { $lowStep } else { $highStep }
            Run-Playwright "play-$frequency.log" @($session, 'run-code', '--filename', $step) | Out-Null
            $expected = "$title $frequency Hz"
            $registered = Wait-Observation "$trial $frequency Hz Windows media registration" {
                (Read-Media).sessions | Where-Object trialTitle -EQ $expected | Select-Object -First 1
            } { param($v) $v.state -eq 'Playing' } 7
            if ($null -eq $rifflo) {
                Write-Record $settingsFile @{ obsBrowserSourceEnabled = $false; broadcastCaptureEnabled = $false; liveCaptureEnabled = $true; preferredSource = $registered.source; topmost = $false }
                $rifflo = Start-Owned $exe @() @{
                    RIFFLO_SETTINGS_PATH = $settingsFile
                    RIFFLO_DIAGNOSTICS = $diagnostic
                    RIFFLO_TEST_MEDIA_PREFIX = $registered.source
                    RIFFLO_EVENT_TRACE = (Join-Path $dir 'rifflo-events.jsonl')
                    __COMPAT_LAYER = 'RunAsInvoker'
                }
            }
            $independent = [ordered]@{
                sampledAt = [DateTimeOffset]::Now.ToString('O')
                media = Read-Media
                audio = Run-Fixture @('--audio-sessions')
                tree = Read-EdgeTree @($testPid)
                ownWindow = Read-Window $testPid
            }
            $samples = @(Read-TrackSamples $diagnostic $expected)
            $summary = Get-TrackSummary $samples $testPid @($independent.tree | Where-Object testProcess | Select-Object -ExpandProperty pid) $edgeBefore
            if ($null -eq $summary) { throw "$trial did not select the verified test session '$expected'." }
            $independent.chosenWindow = if ($summary.rootPid) { Read-Window $summary.rootPid }
            Write-Record "samples-$frequency.json" $samples
            Write-Record "independent-$frequency.json" $independent
            $latest = (Run-Playwright "page-audio-$frequency.json" @($session, '--raw', 'run-code', '--filename', $audioState)) | ConvertFrom-Json
            if ($latest.paused -or $latest.currentTime -le 0 -or $latest.error) { throw "Audio did not play in $trial at $frequency Hz" }
            $results.Add([pscustomobject]@{ trial = $trial; frequencyHz = [int]$frequency; browserPid = $testPid; testWindowAppId = $testWindow.aumid; rifflo = $summary })
            Write-Host "$trial $frequency Hz source=$($summary.source) mode=$($summary.mode) reason=$($summary.match) root=$($summary.rootPid) ($($summary.rootClass))"
        }
        return $results.ToArray()
    } finally {
        if ($knownBrowser) {
            if (!$IdentityOnly -and $testPid -gt 0 -and $testPid -notin $edgeBefore) {
                try { Run-Playwright 'stop-playback.log' @($session, 'run-code', '--filename', $stopStep) | Out-Null } catch { Write-Warning $_.Exception.Message }
            }
            try {
                $close = if ($Kind -eq 'B') { 'close' } else { 'detach' }
                Run-Playwright 'browser-close.log' @($session, $close) | Out-Null
            } catch { Write-Warning $_.Exception.Message }
        }
        if ($testPid -gt 0 -and $testPid -notin $edgeBefore) {
            $ownedBrowser = Get-Process -Id $testPid -ErrorAction SilentlyContinue
            if ($ownedBrowser -and $ownedBrowser.ProcessName -eq 'msedge') { Close-Owned $ownedBrowser }
        }
        Close-Owned $browser
        Close-Owned $rifflo
        Pop-Location
    }
}

$server = $null
$all = [Collections.Generic.List[object]]::new()
try {
    & $dotnet $fixtureDll --generate $assets
    if ($LASTEXITCODE -ne 0) { throw 'Generating the controlled WAV fixtures failed.' }
    $portFile = Join-Path $run 'media-port.txt'
    $server = Start-Owned $node @((Join-Path $PSScriptRoot 'Rifflo.EdgeAttribution.Media.mjs'), $assets, $portFile)
    $port = Wait-Observation 'loopback media fixture HTTP' {
        if (Test-Path -LiteralPath $portFile) { Get-Content -LiteralPath $portFile -TotalCount 1 }
    } { param($v) $v -match '^\d+$' } 10
    $releaseHashes = if (Test-Path -LiteralPath $exe -PathType Leaf) { Get-RiffloReleaseHashes $exe }
    Write-Record (Join-Path $run 'environment.json') @{
        edge = (Get-Item -LiteralPath $edge).VersionInfo.ProductVersion
        exe = if ($releaseHashes) { $releaseHashes.executable }
        dll = if ($releaseHashes) { $releaseHashes.dll }
        identityOnly = [bool]$IdentityOnly
        setTestWindowAppId = [bool]$SetTestWindowAppId
        volume = $Volume
        trialPrefix = $marker
        baselineMedia = Read-Media
    }
    foreach ($iteration in 1..$Repeats) {
        foreach ($kind in $Variant) {
            try {
                foreach ($row in @(Invoke-Trial $kind $iteration $port)) { $all.Add($row) }
            } catch {
                Write-Warning "$kind-$iteration failed: $($_.Exception.Message)"
                $all.Add([pscustomobject]@{ trial = "$kind-$iteration"; error = $_.Exception.Message })
            }
            Write-Record (Join-Path $run 'summary.json') $all.ToArray()
        }
    }
    Write-Record (Join-Path $run 'ending-media.json') (Read-Media)
    Write-Output $run
    if (@($all | Where-Object { $_.PSObject.Properties['error'] }).Count -gt 0) {
        throw 'One or more Edge trials failed to produce a complete observation. See summary.json.'
    }
} finally {
    Close-Owned $server
    $resolvedTestRoot = Resolve-Path -LiteralPath $testRoot -ErrorAction SilentlyContinue
    if ($resolvedTestRoot -and (Split-Path -Parent $resolvedTestRoot.Path) -eq ([IO.Path]::GetTempPath().TrimEnd('\')) -and
        (Split-Path -Leaf $resolvedTestRoot.Path) -match '^Rifflo-EdgeAttribution-[0-9a-f]{32}$' -and
        !((Get-Item -LiteralPath $resolvedTestRoot.Path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $resolvedTestRoot.Path -Recurse -Force -ErrorAction SilentlyContinue
    }
}
