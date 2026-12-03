function Resolve-VerificationFilePath([string]$Path) {
    $provider = $null
    $drive = $null
    # Resolve from PowerShell's current location, including paths that will be created.
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path, [ref]$provider, [ref]$drive)
    if ($provider.Name -ne 'FileSystem') { throw "Verification paths must use the FileSystem provider: $Path" }
    $resolved
}

function Read-JsonSnapshot([string]$Path) {
    if (![IO.File]::Exists($Path)) { return $null }
    try {
        $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete')
        try {
            $reader = [IO.StreamReader]::new($stream)
            $reader.ReadToEnd() | ConvertFrom-Json
        } finally { $stream.Dispose() }
    }
    catch [IO.IOException] { return $null }
    catch [System.ArgumentException] { return $null }
}

function Wait-Observation([string]$Description, [scriptblock]$Observe, [scriptblock]$Condition, [int]$Seconds = 12, [int]$PollMilliseconds = 100) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $last = & $Observe
        if ($null -ne $last -and (& $Condition $last)) { return $last }
        Start-Sleep -Milliseconds $PollMilliseconds
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    throw "$Description did not reach the expected state. Last observation: $($last | ConvertTo-Json -Depth 8 -Compress)"
}

function Save-Evidence([string]$Name, $Value) {
    $path = Join-Path $EvidenceDirectory $Name
    ConvertTo-Json -InputObject $Value -Depth 12 | Set-Content -LiteralPath $path -Encoding UTF8
}

function Open-VerificationEvidenceLock([string]$Directory, [string]$Description) {
    $path = Join-Path $Directory '.phase.lock'
    try { [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] {
        if (($_.Exception.GetBaseException().HResult -band 0xffff) -notin 32, 33) { throw }
        throw "Another $Description is using this evidence directory: $Directory"
    }
}

function Add-Assertion([string]$Name, [bool]$Passed, $Detail) {
    $script:assertions.Add([pscustomobject]@{ check = $Name; passed = $Passed; detail = $Detail })
    Write-Host ('{0} {1}' -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Name)
}

function Register-TestProcess([Diagnostics.Process]$Process) {
    $script:ownedProcesses.Add($Process)
    return $Process
}

function Stop-TestProcess([Diagnostics.Process]$Process) {
    if ($null -eq $Process -or $Process.HasExited) { return }
    $Process.CloseMainWindow() | Out-Null
    if (!$Process.WaitForExit(2000)) { $Process.Kill($true); $Process.WaitForExit(3000) | Out-Null }
}

function Initialize-VerificationNative {
    if (!('RiffloVerificationNative' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'Rifflo.Verification.Native.cs')
    }
}

function Get-RiffloExecutionLevel([string]$Executable) {
    if (!(Test-Path -LiteralPath $Executable -PathType Leaf)) {
        throw "Release executable not found at $Executable."
    }
    Initialize-VerificationNative
    $manifest = [xml]::new()
    $stream = [IO.MemoryStream]::new([RiffloVerificationNative]::ReadEmbeddedManifest($Executable))
    try { $manifest.Load($stream) }
    finally { $stream.Dispose() }
    $level = $manifest.SelectSingleNode("//*[local-name()='requestedExecutionLevel']")
    if ($null -eq $level) { throw "The release executable does not declare an execution level: $Executable." }
    $level.GetAttribute('level')
}

function Get-RiffloReleaseHashes([string]$Executable) {
    $dll = Join-Path (Split-Path -Parent $Executable) 'Rifflo.dll'
    [pscustomobject]@{
        executable = (Get-FileHash -LiteralPath $Executable -Algorithm SHA256).Hash
        dll = if (Test-Path -LiteralPath $dll -PathType Leaf) { (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash }
    }
}

function Test-VerificationShellElevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } finally { $identity.Dispose() }
}

function Assert-RiffloLaunchShell([string]$Executable) {
    $level = Get-RiffloExecutionLevel $Executable
    if ($level -eq 'requireAdministrator' -and !(Test-VerificationShellElevated)) {
        throw "Run from an elevated PowerShell 7 window using the same Windows account as Explorer. The release requires elevation and the test settings are set by the verification shell. Release: $Executable"
    }
    $level
}

function Start-Rifflo([string]$EventTracePath) {
    $null = Assert-RiffloLaunchShell $script:exe
    $previousSettings = $env:RIFFLO_SETTINGS_PATH
    $previousDiagnostics = $env:RIFFLO_DIAGNOSTICS
    $previousMediaPrefix = $env:RIFFLO_TEST_MEDIA_PREFIX
    $previousEventTrace = $env:RIFFLO_EVENT_TRACE
    try {
        $env:RIFFLO_SETTINGS_PATH = $script:settingsPath
        $env:RIFFLO_DIAGNOSTICS = $script:diagPath
        $env:RIFFLO_TEST_MEDIA_PREFIX = if ($Mode -eq 'Edge') { $null } else { 'Rifflo.Verification.' }
        $env:RIFFLO_EVENT_TRACE = if ($EventTracePath) { $EventTracePath } else { $null }
        # A redirected caller must be able to finish while the verification instance is still running.
        Register-TestProcess (Start-Process -FilePath $script:exe -WorkingDirectory (Split-Path $script:exe) -PassThru)
    } finally {
        $env:RIFFLO_SETTINGS_PATH = $previousSettings
        $env:RIFFLO_DIAGNOSTICS = $previousDiagnostics
        $env:RIFFLO_TEST_MEDIA_PREFIX = $previousMediaPrefix
        $env:RIFFLO_EVENT_TRACE = $previousEventTrace
    }
}

function Get-Diagnostics {
    $sample = Read-JsonSnapshot $script:diagPath
    if ($null -ne $sample -and $sample.title -and $sample.source -notlike 'Rifflo.Verification.*' -and $sample.title -notin 'Rifflo Edge 200 Hz', 'Rifflo Edge 6000 Hz') {
        $sample.title = '[existing desktop media session]'
        $sample.artist = ''
    }
    return $sample
}

function Wait-Diagnostics([string]$Description, [scriptblock]$Condition, [int]$Seconds = 15) {
    Wait-Observation $Description { Get-Diagnostics } $Condition $Seconds
}

function Get-DiagnosticElapsedSeconds([object]$First, [object]$Last) {
    ($Last.stopwatchTimestamp - $First.stopwatchTimestamp) / $First.stopwatchFrequency
}

function Get-PlaybackFixtureRuntime {
    $runtimeRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\.tools\dotnet'))
    if (Test-Path -LiteralPath (Join-Path $runtimeRoot 'dotnet.exe') -PathType Leaf) { return $runtimeRoot }
}

function Invoke-VerificationSdk([string]$Dotnet) {
    # The SDK locates global.json from the working directory before it reads the project path.
    Push-Location -LiteralPath (Join-Path $PSScriptRoot '..')
    try { & $Dotnet @args }
    finally { Pop-Location }
}

function Invoke-PlaybackFixtureExecutable {
    $previousRuntime = $env:DOTNET_ROOT_X64
    try {
        $runtimeRoot = Get-PlaybackFixtureRuntime
        if ($runtimeRoot) { $env:DOTNET_ROOT_X64 = $runtimeRoot }
        & $script:fixture @args
    } finally { $env:DOTNET_ROOT_X64 = $previousRuntime }
}

function Start-PlaybackFixtureExecutable([string[]]$ArgumentList) {
    $environment = @{}
    $runtimeRoot = Get-PlaybackFixtureRuntime
    if ($runtimeRoot) { $environment.DOTNET_ROOT_X64 = $runtimeRoot }
    Start-Process -FilePath $script:fixture -ArgumentList $ArgumentList -Environment $environment -WindowStyle Hidden -PassThru
}

function Start-PlaybackFixture([string]$Slot) {
    $command = Join-Path $script:tempDir "$Slot.json"
    $status = Join-Path $script:tempDir "$Slot.status.json"
    [IO.File]::Delete($command)
    [IO.File]::Delete($status)
    $aumid = "Rifflo.Verification.$Slot"
    $process = Register-TestProcess (Start-PlaybackFixtureExecutable @("`"$command`"", $aumid, "RiffloFixture$Slot"))
    [pscustomobject]@{ process = $process; aumid = $aumid; command = $command; status = $status }
}

function Set-Playback([object]$Player, [string]$Title, [string]$File, [string]$State = 'playing', [switch]$NoWait,
    [string]$Artist, [string]$AlbumTitle, [uint32]$TrackNumber, [switch]$AudioDisconnected, [int]$PollMilliseconds = 100,
    [switch]$PassThru) {
    $token = [guid]::NewGuid().ToString()
    $request = @{ title = $Title; file = (Join-Path $script:tempDir $File); state = $State; token = $token }
    if ($PSBoundParameters.ContainsKey('Artist')) { $request.artist = $Artist }
    if ($PSBoundParameters.ContainsKey('AlbumTitle')) { $request.albumTitle = $AlbumTitle }
    if ($PSBoundParameters.ContainsKey('TrackNumber')) { $request.trackNumber = $TrackNumber }
    if ($AudioDisconnected) { $request.audioDisconnected = $true }
    $scratch = $Player.command + '.tmp'
    ConvertTo-Json -InputObject $request -Compress | Set-Content -LiteralPath $scratch -Encoding UTF8
    [IO.File]::Move($scratch, $Player.command, $true)
    if (!$NoWait) {
        $ack = Wait-Observation "$Title fixture transport" { Read-JsonSnapshot $Player.status } { param($s) $s.token -eq $token } `
            -PollMilliseconds $PollMilliseconds
        if ($ack.error) { throw "Playback fixture rejected ${Title}: $($ack.error)" }
        if ($PassThru) { return $ack }
    }
}

function Get-PlaybackSessions {
    $result = (Invoke-PlaybackFixtureExecutable --sessions | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate GSMTC sessions.' }
    foreach ($session in $result.sessions) {
        if ($session.sourceAppUserModelId -notlike 'Rifflo.Verification.*' -and $session.title -notin 'Rifflo Edge 200 Hz', 'Rifflo Edge 6000 Hz') {
            $session.title = '[existing desktop media session]'
            $session.artist = ''
        }
    }
    return $result
}

function Get-AudioSessions {
    $result = (Invoke-PlaybackFixtureExecutable --audio-sessions | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate the default multimedia endpoint audio sessions.' }
    return $result
}

function Get-ProcessSample([Diagnostics.Process]$Process) {
    $Process.Refresh()
    if ($Process.HasExited) { throw "Rifflo PID $($Process.Id) exited while collecting samples." }
    $memory = Get-CimInstance -ClassName Win32_PerfRawData_PerfProc_Process -Filter "IDProcess = $($Process.Id)"
    if ($null -eq $memory) { throw "No performance counters for PID $($Process.Id)." }
    [pscustomobject]@{
        utc = [DateTimeOffset]::UtcNow.ToString('O')
        processId = $Process.Id
        cpuSeconds = $Process.TotalProcessorTime.TotalSeconds
        privateWorkingSetBytes = $memory.WorkingSetPrivate
        privateBytes = $memory.PrivateBytes
        threadCount = $memory.ThreadCount
        handleCount = $memory.HandleCount
        diagnostics = Get-Diagnostics
    }
}

function Measure-RiffloPhase([Diagnostics.Process]$Process, [string]$Phase, [int]$Seconds) {
    $raw = [System.Collections.Generic.List[object]]::new()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $sample = Get-ProcessSample $Process
        Add-Member -InputObject $sample -NotePropertyName 'elapsedSeconds' -NotePropertyValue $timer.Elapsed.TotalSeconds
        $raw.Add($sample)
        if ($timer.Elapsed.TotalSeconds -ge $Seconds) { break }
        Start-Sleep -Seconds 2
    } while ($true)
    $first = $raw[0]
    $last = $raw[$raw.Count - 1]
    $elapsed = $last.elapsedSeconds - $first.elapsedSeconds
    $cores = [Environment]::ProcessorCount
    $cpu = $last.cpuSeconds - $first.cpuSeconds
    $workingSet = $raw.privateWorkingSetBytes | Measure-Object -Average -Minimum -Maximum
    $summary = [pscustomobject]@{
        phase = $Phase
        elapsedSeconds = [math]::Round($elapsed, 3)
        sampleCount = $raw.Count
        cpuSeconds = [math]::Round($cpu, 3)
        logicalProcessorCount = $cores
        cpuPercentAllLogicalProcessors = [math]::Round(100 * $cpu / ($cores * $elapsed), 4)
        cpuPercentOfOneLogicalProcessor = [math]::Round(100 * $cpu / $elapsed, 4)
        privateWorkingSetMiB = [pscustomobject]@{
            min = [math]::Round($workingSet.Minimum / 1MB, 3)
            mean = [math]::Round($workingSet.Average / 1MB, 3)
            max = [math]::Round($workingSet.Maximum / 1MB, 3)
        }
        packets = $last.diagnostics.packetCount - $first.diagnostics.packetCount
        fft = $last.diagnostics.fftCount - $first.diagnostics.fftCount
        draw = $last.diagnostics.drawCount - $first.diagnostics.drawCount
        diagnosticTimeSpanSeconds = Get-DiagnosticElapsedSeconds $first.diagnostics $last.diagnostics
        sampledStates = @($raw.diagnostics.state | Sort-Object -Unique)
        sampledVisibility = @($raw.diagnostics.visible | Sort-Object -Unique)
        sampledCapture = @($raw.diagnostics.capturing | Sort-Object -Unique)
        start = $first
        end = $last
    }
    Save-Evidence "$Phase.samples.json" $raw.ToArray()
    Save-Evidence "$Phase.summary.json" $summary
    Write-Host ('{0} {1:N3}s CPU {2:N4}% private WS max {3:N3} MiB' -f $Phase,$summary.elapsedSeconds,$summary.cpuPercentAllLogicalProcessors,$summary.privateWorkingSetMiB.max)
    return $summary
}

function Initialize-DesktopInspection {
    Initialize-VerificationNative
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase,System.Drawing.Common
}

function Find-UiaExact([object]$Root, [string]$Value, [string]$Property = 'Name', [int]$ProcessId = 0) {
    $type = [System.Windows.Automation.AutomationElement]
    $propertyId = if ($Property -eq 'AutomationId') { $type::AutomationIdProperty } else { $type::NameProperty }
    $condition = [System.Windows.Automation.PropertyCondition]::new($propertyId, $Value)
    if ($ProcessId) {
        $processCondition = [System.Windows.Automation.PropertyCondition]::new($type::ProcessIdProperty, $ProcessId)
        $condition = [System.Windows.Automation.AndCondition]::new($condition, $processCondition)
    }
    $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Find-UiaInWindows([object[]]$Windows, [string]$Name) {
    foreach ($window in $Windows) {
        try {
            $element = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$window.Hwnd)
            if ($element.Current.Name -eq $Name) { return $element }
            $match = Find-UiaExact $element $Name
            if ($null -ne $match) { return $match }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
    }
}

function Find-RiffloWindow([Diagnostics.Process]$Process, [string]$Title, [switch]$IncludeHidden) {
    [RiffloVerificationNative]::Windows($Process.Id) | Where-Object { $_.Title -eq $Title -and ($IncludeHidden -or $_.Visible) } | Select-Object -First 1
}

function Get-UiaClickPoint([object]$Element) {
    $rect = $Element.Current.BoundingRectangle
    if ($rect.IsEmpty -or $rect.Width -le 0 -or $rect.Height -le 0) { throw 'UIA element has no visible bounds.' }
    [pscustomobject]@{ x = [int]($rect.Left + $rect.Width / 2); y = [int]($rect.Top + $rect.Height / 2) }
}

function Invoke-Uia([object]$Element) {
    try {
        $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    } catch [System.InvalidOperationException] {
        $point = Get-UiaClickPoint $Element
        [RiffloVerificationNative]::Click($point.x, $point.y, $false)
    }
}

function Get-SettingControl([object]$Root, [string]$Id) {
    $control = Find-UiaExact $Root $Id 'AutomationId'
    if ($null -eq $control) { throw "The settings control $Id is missing." }
    $control
}

function Select-SettingOption([object]$Root, [string]$Id, [string]$Name) {
    $combo = Get-SettingControl $Root $Id
    $expansion = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expansion.Expand()
    $option = Wait-Observation "$Name in $Id" {
        $item = Find-UiaExact $combo $Name
        if ($null -eq $item) {
            $windows = @([RiffloVerificationNative]::Windows($script:rifflo.Id) | Where-Object Visible)
            $item = Find-UiaInWindows $windows $Name
        }
        $item
    } { $true } 4
    $selection = $null
    $item = $option
    while ($null -ne $item -and $item.Current.ProcessId -eq $script:rifflo.Id) {
        if ($item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) { break }
        $item = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($item)
    }
    if ($null -ne $selection) {
        $selection.Select()
    } else {
        $point = Get-UiaClickPoint $option
        if ([RiffloVerificationNative]::WindowAt($point.x, $point.y).ProcessId -ne $script:rifflo.Id) { throw "The option $Name is obscured." }
        [RiffloVerificationNative]::Click($point.x, $point.y, $false)
    }
    if ($expansion.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $expansion.Collapse() }
}

function Set-SettingNumber([object]$Root, [string]$Id, [double]$Value) {
    $control = Get-SettingControl $Root $Id
    $control.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).SetValue($Value)
}

function Set-SettingToggle([object]$Root, [string]$Id, [bool]$Enabled) {
    $control = Get-SettingControl $Root $Id
    $toggle = $control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if (($toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) -ne $Enabled) { $toggle.Toggle() }
}

$script:verificationInstanceIdentity = $null

function Get-IsolatedInstanceName {
    if ($null -ne $script:verificationInstanceIdentity -and $script:verificationInstanceIdentity.path -ceq $script:settingsPath) {
        return $script:verificationInstanceIdentity.name
    }

    $placementProject = Join-Path $PSScriptRoot '..\tests\Rifflo.PlacementChecks\Rifflo.PlacementChecks.csproj'
    $placementBuild = Join-Path $script:tempDir 'placement-build'
    $runtimeRoot = Get-PlaybackFixtureRuntime
    $dotnet = if ($runtimeRoot) { Join-Path $runtimeRoot 'dotnet.exe' } else { (Get-Command dotnet).Source }
    $name = Invoke-VerificationSdk $dotnet run --project $placementProject -c Release --artifacts-path $placementBuild --no-launch-profile --verbosity quiet -- --instance-name $script:settingsPath |
        Select-Object -Last 1
    if ($LASTEXITCODE -ne 0 -or $name -notmatch '^Local\\Rifflo\.[0-9A-Fa-f]+\.[0-9A-F]{64}$') {
        throw 'Resolving the isolated verification profile mutex failed.'
    }

    $script:verificationInstanceIdentity = [pscustomobject]@{ path = $script:settingsPath; name = $name }
    $name
}

function Get-RiffloTrayNames([string]$ExplicitName) {
    if ($ExplicitName) { return $ExplicitName }

    $instanceHash = (Get-IsolatedInstanceName).Split('.')[-1]
    $canonicalName = 'Rifflo (' + $instanceHash.Substring(0, 8) + ')'
    $canonicalName

    # Older published builds use the supplied profile path without following its parent aliases.
    $normalizedPath = [IO.Path]::GetFullPath($script:settingsPath).ToUpperInvariant()
    $legacyHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($normalizedPath)))
    $legacyName = 'Rifflo (' + $legacyHash.Substring(0, 8) + ')'
    if ($legacyName -cne $canonicalName) { $legacyName }
}

function Get-VisibleTrayIcon([int]$ExplorerProcessId, [string[]]$Names) {
    $classes = @('Shell_TrayWnd','Shell_SecondaryTrayWnd','TopLevelWindowForOverflowXamlIsland','NotifyIconOverflowWindow')
    $windows = @([RiffloVerificationNative]::Windows($ExplorerProcessId) | Where-Object { $_.Visible -and $_.ClassName -in $classes })
    foreach ($name in $Names) {
        $icon = Find-UiaInWindows $windows $name
        if ($null -eq $icon -or $icon.Current.IsOffscreen) { continue }
        $point = Get-UiaClickPoint $icon
        $hit = [RiffloVerificationNative]::WindowAt($point.x, $point.y)
        if ($hit.ProcessId -eq $ExplorerProcessId -and $hit.ClassName -in $classes) {
            return $icon
        }
    }
    return $null
}

function Find-TrayRifflo([string]$TrayName) {
    $trayNames = @(Get-RiffloTrayNames $TrayName)
    $description = $trayNames -join ' / '
    $tray = [RiffloVerificationNative]::Windows(0) | Where-Object ClassName -EQ 'Shell_TrayWnd' | Select-Object -First 1
    if ($null -ne $tray) {
        $icon = Get-VisibleTrayIcon $tray.ProcessId $trayNames
        if ($null -ne $icon) { return $icon }

        $trayRoot = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$tray.Hwnd)
        $button = Find-UiaExact $trayRoot 'SystemTray.ChevronIcon' 'AutomationId'
        if ($null -eq $button) {
            foreach ($label in @('显示隐藏的图标','显示隐藏图标','Show hidden icons','Hidden icons','隐藏的图标')) {
                $button = Find-UiaExact $trayRoot $label
                if ($null -ne $button) { break }
            }
        }
        if ($null -ne $button) {
            $point = Get-UiaClickPoint $button
            [RiffloVerificationNative]::Click($point.x, $point.y, $false)
            Start-Sleep -Milliseconds 450
            return Wait-Observation "$description in tray overflow" { Get-VisibleTrayIcon $tray.ProcessId $trayNames } { $true } 5
        }
    }

    throw "$description could not be found in the tray or notification overflow."
}

function Find-RiffloTrayMenuPoint([string]$Label, [int]$ProcessId) {
    $windows = @([RiffloVerificationNative]::Windows($ProcessId) | Where-Object Visible)
    $element = Find-UiaInWindows $windows $Label
    if ($null -ne $element) {
        try {
            if (!$element.Current.IsOffscreen) { return Get-UiaClickPoint $element }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] { }
    }
    foreach ($window in $windows | Where-Object ClassName -like 'WindowsForms10.Window.20808.app.*') {
        $point = [RiffloVerificationNative]::FindNativeMenuItem($window.Hwnd, $ProcessId, $Label)
        if ($null -ne $point) { return $point }
    }
}

function Invoke-RiffloTray([string]$Label, [string]$TrayName) {
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            $icon = Find-TrayRifflo $TrayName
            $point = Get-UiaClickPoint $icon
            [RiffloVerificationNative]::Click($point.x, $point.y, $true)
            $point = Wait-Observation "Rifflo tray menu: $Label" {
                Find-RiffloTrayMenuPoint $Label $script:rifflo.Id
            } { $true } 2
            $hit = [RiffloVerificationNative]::WindowAt($point.x, $point.y)
            if ($hit.ProcessId -ne $script:rifflo.Id) { throw "The test instance's tray menu is obscured." }
            [RiffloVerificationNative]::Click($point.x, $point.y, $false)
            return
        } catch {
            if ($attempt -eq 3) { throw }
        }
    }
}

function Save-ScreenCrop([string]$FileName, [int]$X, [int]$Y, [int]$Width, [int]$Height) {
    $bitmap = [System.Drawing.Bitmap]::new($Width, $Height)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try { $graphics.CopyFromScreen($X, $Y, 0, 0, $bitmap.Size) }
        finally { $graphics.Dispose() }
        $bitmap.Save((Join-Path $EvidenceDirectory $FileName), [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $bitmap.Dispose() }
}
