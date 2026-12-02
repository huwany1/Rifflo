$script:broadcastWindowTitle = 'Rifflo 直播输出'
$script:broadcastWindowClass = 'Rifflo.BroadcastOutput'
$script:desktopWindowTitle = 'Rifflo 桌面悬浮窗'
$script:broadcastItemName = '启用直播输出'

function New-IsolatedBroadcastPackage([string]$PublishedExe, [string]$TestRoot) {
    $source = Get-Item -LiteralPath $PublishedExe
    $alias = 'Rifflo.BroadcastVerification.exe'
    if (Test-Path -LiteralPath (Join-Path $source.Directory.FullName $alias)) {
        throw "The published package already contains $alias."
    }

    $destination = New-Item -ItemType Directory -Path (Join-Path $TestRoot 'broadcast-package')
    $executable = Join-Path $destination.FullName $alias
    foreach ($item in Get-ChildItem -LiteralPath $source.Directory.FullName -Force) {
        if ($item.FullName -eq $source.FullName) {
            Copy-Item -LiteralPath $item.FullName -Destination $executable
        } else {
            Copy-Item -LiteralPath $item.FullName -Destination $destination.FullName -Recurse
        }
    }
    $hashes = foreach ($name in @($source.Name, 'Rifflo.dll', 'Rifflo.deps.json', 'Rifflo.runtimeconfig.json')) {
        $published = Join-Path $source.Directory.FullName $name
        if ($name -ne $source.Name -and !(Test-Path -LiteralPath $published -PathType Leaf)) { continue }
        $staged = if ($name -eq $source.Name) { $executable } else { Join-Path $destination.FullName $name }
        $publishedHash = (Get-FileHash -LiteralPath $published -Algorithm SHA256).Hash
        $stagedHash = (Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash
        if ($stagedHash -ne $publishedHash) { throw "Isolated broadcast copy differs from the release for $name." }
        [pscustomobject]@{ Published = $published; Staged = $staged; Sha256 = $publishedHash }
    }
    [pscustomobject]@{
        Executable = $executable
        FileCount = @(Get-ChildItem -LiteralPath $destination.FullName -Recurse -File -Force).Count
        VerifiedFiles = @($hashes)
    }
}

function Get-BroadcastSetting([object]$Settings) {
    $control = Get-SettingControl $Settings 'BroadcastCaptureEnabled'
    $toggle = $control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On
}

function Get-BroadcastTrayState([switch]$Click) {
    $icon = Find-TrayRifflo
    $point = Get-UiaClickPoint $icon
    [RiffloVerificationNative]::Click($point.x, $point.y, $true)
    $clicked = $false
    try {
        $item = Wait-Observation 'broadcast tray menu item' {
            Find-UiaInWindows @([RiffloVerificationNative]::Windows($script:rifflo.Id) | Where-Object Visible) $script:broadcastItemName
        } { $true } 3
        $point = Get-UiaClickPoint $item
        $hit = [RiffloVerificationNative]::WindowAt($point.x, $point.y)
        if ($hit.ProcessId -ne $script:rifflo.Id) { throw 'The test instance tray menu is obscured.' }
        $toggle = $null
        if ($item.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$toggle)) {
            $checked = $toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On
        } else {
            $checked = [RiffloVerificationNative]::MenuItemChecked($point.x, $point.y)
        }
        if ($Click) {
            [RiffloVerificationNative]::Click($point.x, $point.y, $false)
            $clicked = $true
        }
        return $checked
    } finally {
        if (!$clicked) {
            [RiffloVerificationNative]::SetKey(0x1B, $true)
            [RiffloVerificationNative]::SetKey(0x1B, $false)
        }
    }
}

function Wait-BroadcastWindow {
    Wait-Observation 'one independent 640 × 128 broadcast HWND remains visible and unminimized' {
        [RiffloVerificationNative]::Windows($script:rifflo.Id) | Where-Object {
            $_.Title -eq $script:broadcastWindowTitle -or $_.ClassName -eq $script:broadcastWindowClass
        }
    } {
        param($window) @($window).Count -eq 1 -and $window.Visible -and !$window.Minimized -and $window.Title -eq $script:broadcastWindowTitle -and
            $window.ClassName -eq $script:broadcastWindowClass -and ($window.ExtendedStyle -band 0x80) -eq 0 -and
            $window.Bounds.Right - $window.Bounds.Left -eq 640 -and $window.Bounds.Bottom - $window.Bounds.Top -eq 128 -and
            $window.ClientWidth -eq 640 -and $window.ClientHeight -eq 128
    } 5
}

function Get-BroadcastDesktopCoverage([object]$Window) {
    $monitors = @([RiffloVerificationNative]::Monitors())
    $bounds = $Window.Bounds
    $intersections = @(foreach ($monitor in $monitors) {
        $left = [math]::Max($bounds.Left, $monitor.Bounds.Left)
        $top = [math]::Max($bounds.Top, $monitor.Bounds.Top)
        $right = [math]::Min($bounds.Right, $monitor.Bounds.Right)
        $bottom = [math]::Min($bounds.Bottom, $monitor.Bounds.Bottom)
        if ($left -lt $right -and $top -lt $bottom) {
            [pscustomobject]@{ monitor = $monitor.Device; left = $left; top = $top; width = $right - $left; height = $bottom - $top }
        }
    })
    [pscustomobject]@{ output = $Window; monitors = $monitors; intersections = $intersections }
}

function Assert-BroadcastKeyNotVisibleOnDesktop([object]$Window, [string]$Stage) {
    $coverage = Get-BroadcastDesktopCoverage $Window
    $layered = [RiffloVerificationNative]::ReadLayeredAttributes($Window.Hwnd)
    $fullyOnOneDisplay = @($coverage.intersections | Where-Object { $_.width -eq 640 -and $_.height -eq 128 }).Count -eq 1
    $keyPixels = 0
    foreach ($rect in $coverage.intersections) {
        $bitmap = [System.Drawing.Bitmap]::new($rect.width, $rect.height)
        try {
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            try { $graphics.CopyFromScreen($rect.left, $rect.top, 0, 0, $bitmap.Size) }
            finally { $graphics.Dispose() }
            for ($y = 0; $y -lt $rect.height; $y++) {
                for ($x = 0; $x -lt $rect.width; $x++) {
                    if (($bitmap.GetPixel($x, $y).ToArgb() -band 0xFFFFFF) -eq 0xFF00FF) { $keyPixels++ }
                }
            }
        } finally { $bitmap.Dispose() }
    }
    Add-Assertion "the full key-color output stays available at desktop Alpha 1 without a visible key-color panel $Stage" (
        $fullyOnOneDisplay -and $Window.Visible -and !$Window.Minimized -and $keyPixels -eq 0 -and
        $null -ne $layered -and $layered.Alpha -eq 1 -and ($layered.Flags -band 2) -ne 0
    ) @{ keyPixels = $keyPixels; nativeLayeredAttributes = $layered; placement = $coverage }
}

function Wait-BroadcastDesktopWindow([bool]$Locked, [bool]$Topmost = $true) {
    $expected = 0x08080080 -bor $(if ($Locked) { 0x20 } else { 0 }) -bor $(if ($Topmost) { 0x08 } else { 0 })
    Wait-Observation 'real overlay native styles' {
        Find-RiffloWindow $script:rifflo $script:desktopWindowTitle
    } { param($w) ($w.ExtendedStyle -band 0x080800A8) -eq $expected } 5
}

function Test-BroadcastBounds([object]$Before, [object]$After) {
    $Before.Hwnd -eq $After.Hwnd -and $Before.Bounds.Left -eq $After.Bounds.Left -and
        $Before.Bounds.Top -eq $After.Bounds.Top -and $Before.Bounds.Right -eq $After.Bounds.Right -and
        $Before.Bounds.Bottom -eq $After.Bounds.Bottom
}

function Assert-BroadcastProcess {
    $script:rifflo.Refresh()
    $actualPath = $script:rifflo.MainModule.FileName
    $expectedImageHash = (Get-FileHash -LiteralPath $script:publishedExe -Algorithm SHA256).Hash
    $actualImageHash = (Get-FileHash -LiteralPath $actualPath -Algorithm SHA256).Hash
    $token = Invoke-PlaybackFixtureExecutable --integrity $script:rifflo.Id | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'Reading the published process token failed.' }
    Add-Assertion 'test process runs the requested release image bytes with an elevated token' (
        $actualPath -eq $script:exe -and $actualImageHash -eq $expectedImageHash -and
        $token.elevated -and $token.integrityRid -ge 0x3000
    ) @{
        pid = $script:rifflo.Id; actualPath = $actualPath; expectedPath = $script:exe; publishedPath = $script:publishedExe
        actualSha256 = $actualImageHash; expectedSha256 = $expectedImageHash; token = $token
    }
}

function Assert-BroadcastManifest {
    $manifest = [System.Xml.XmlDocument]::new()
    $bytes = [RiffloVerificationNative]::ReadEmbeddedManifest($script:exe)
    $stream = [IO.MemoryStream]::new($bytes)
    try { $manifest.Load($stream) }
    finally { $stream.Dispose() }
    $element = $manifest.SelectSingleNode("//*[local-name()='requestedExecutionLevel']")
    Add-Assertion 'published executable embeds requireAdministrator with uiAccess disabled' (
        $null -ne $element -and $element.GetAttribute('level') -eq 'requireAdministrator' -and
        $element.GetAttribute('uiAccess') -eq 'false'
    ) @{ path = $script:exe; executionLevel = if ($null -ne $element) { $element.OuterXml } }
}

function Test-BroadcastClickThrough([object]$Overlay) {
    $clickLog = Join-Path $script:tempDir 'broadcast-clicks.txt'
    foreach ($shade in @('light', 'dark')) {
        $surface = Start-ClickSurface $Overlay $shade $clickLog
        try {
            $backdrop = Wait-Observation "$shade background" {
                Find-RiffloWindow $surface 'Rifflo verification click surface'
            } { $true }
            $cornerX = $backdrop.Bounds.Left + 4
            $cornerY = $backdrop.Bounds.Top + 4
            if ([RiffloVerificationNative]::WindowAt($cornerX, $cornerY).Hwnd -ne $backdrop.Hwnd) {
                throw 'The verification backdrop is obscured.'
            }
            [RiffloVerificationNative]::Click($cornerX, $cornerY, $false)
            foreach ($part in @('title', 'spectrum')) {
                $point = Get-OverlayDragPoint $Overlay (Get-Diagnostics) $part
                $before = [RiffloVerificationNative]::Foreground()
                $focusBefore = [RiffloVerificationNative]::KeyboardFocus()
                $hit = [RiffloVerificationNative]::WindowAt($point.x, $point.y)
                if ($hit.Hwnd -ne $backdrop.Hwnd) { throw "The verification backdrop is not under the $part click." }
                $clicks = Get-ClickCount $clickLog
                [RiffloVerificationNative]::Click($point.x, $point.y, $false)
                $received = Wait-Observation "$shade backdrop receives the click on $part" {
                    Get-ClickCount $clickLog
                } { param($count) $count -gt $clicks } 4
                $after = [RiffloVerificationNative]::Foreground()
                $focusAfter = [RiffloVerificationNative]::KeyboardFocus()
                Add-Assertion "broadcast lock passes $part click to $shade backdrop without changing focus" (
                    $hit.ProcessId -eq $surface.Id -and $before.ProcessId -eq $surface.Id -and
                    $after.Hwnd -eq $before.Hwnd -and $focusBefore -ne 0 -and $focusAfter -eq $focusBefore -and
                    $received -eq $clicks + 1
                ) @{ pointer = $point; hit = $hit; foregroundBefore = $before; foregroundAfter = $after; focusBefore = $focusBefore; focusAfter = $focusAfter }
            }
            $b = $Overlay.Bounds
            $image = "broadcast-lock-$shade.png"
            Save-ScreenCrop $image ($b.Left - 8) ($b.Top - 8) ($b.Right - $b.Left + 16) ($b.Bottom - $b.Top + 16)
            $pixels = Read-OverlayPixels $image ($b.Left - 8)
            Add-Assertion "broadcast desktop spectrum and visible backdrop pixels on $shade" (
                $pixels.spectrumPixels -gt 20 -and $pixels.matchingBackgroundFraction -gt 0.4
            ) $pixels
        } finally { Stop-TestProcess $surface }
    }
}

function Test-BroadcastAppearance([object]$Settings, [long]$DesktopHandle, [long]$OutputHandle, [object]$Player) {
    $layouts = @('上频谱、下歌名','上歌名、下频谱','左歌名、右频谱','左频谱、右歌名')
    $positions = for ($layout = 0; $layout -lt $layouts.Count; $layout++) {
        Select-SettingOption $Settings 'Layout' $layouts[$layout]
        $sample = Wait-Diagnostics 'desktop layout aligns while output keeps the same HWND' {
            param($s) $s.visible -and $s.overlayWindowHandle -eq $DesktopHandle -and
                $s.broadcastWindowHandle -eq $OutputHandle -and (Test-LayoutAlignment $s.overlayLayout $layout)
        }
        [pscustomobject]@{ layout = $layouts[$layout]; desktopGeometry = $sample.overlayLayout; hwnd = $sample.broadcastWindowHandle }
    }
    Add-Assertion 'four desktop layouts update while the independent capture HWND remains stable' ($positions.Count -eq 4) $positions

    Select-SettingOption $Settings 'Layout' $layouts[0]
    Set-SettingNumber $Settings 'TextWidth' 160
    $newTitle = 'A second long title rolls to the end during capture verification'
    Set-Playback $Player $newTitle 'dynamic.wav' -Artist 'Rifflo artist'
    foreach ($mode in @('Live', 'ManualPreset')) {
        $live = $mode -eq 'Live'
        Set-SettingToggle $Settings 'LiveCaptureEnabled' $live
        $cadence = foreach ($rate in @(30, 60)) {
            Set-SettingToggle $Settings 'Animation60Fps' ($rate -eq 60)
            $from = Wait-Diagnostics "long title scrolling at $rate FPS with $mode spectrum" {
                param($s) $s.title -eq $newTitle -and $s.visible -and $s.overlayWindowHandle -eq $DesktopHandle -and
                    $s.broadcastWindowHandle -eq $OutputHandle -and
                    $s.animationFrameRate -eq $rate -and $s.spectrumMode -eq $mode -and
                    $s.liveCaptureEnabled -eq $live -and $s.captureRunning -eq $live -and $s.overlayLayout.captionOffset -gt 5 -and
                    @($s.broadcastBands | Where-Object { $_ -gt 0 }).Count -gt 0
            }
            $to = Wait-Diagnostics 'subsequent frame rate sample' {
                param($s) $s.stopwatchTimestamp - $from.stopwatchTimestamp -ge $from.stopwatchFrequency * 1.1
            } 5
            $seconds = ($to.stopwatchTimestamp - $from.stopwatchTimestamp) / $from.stopwatchFrequency
            [pscustomobject]@{
                requested = $rate
                animationTicksPerSecond = ($to.animationTickCount - $from.animationTickCount) / $seconds
                captionOffsetChanged = $to.captionOffsetCommitCount -gt $from.captionOffsetCommitCount
                spectrumGeometryChanged = $to.spectrumChangedCount -gt $from.spectrumChangedCount
                outputUsesSameBands = ($to.broadcastBands -join ',') -eq ($to.bands -join ',')
                time = $seconds
            }
        }
        Add-Assertion "broadcast $mode spectrum and long title animate at 30 and 60 FPS" (
            @($cadence | Where-Object {
                $_.captionOffsetChanged -and $_.spectrumGeometryChanged -and $_.outputUsesSameBands -and
                [math]::Abs($_.requested - $_.animationTicksPerSecond) -le 5
            }).Count -eq 2
        ) $cadence
    }

    Set-SettingToggle $Settings 'SpectrumEnabled' $false
    $noSpectrum = Wait-Diagnostics 'broadcast spectrum off without changing output identity' {
        param($s) !$s.spectrumEnabled -and !$s.spectrumVisible -and $s.broadcastWindowHandle -eq $OutputHandle -and
            $s.broadcastPlayback -eq 'Playing' -and @($s.broadcastBands | Where-Object { $_ -gt 0 }).Count -eq 0
    }
    Set-SettingToggle $Settings 'SpectrumEnabled' $true
    Select-SettingOption $Settings 'BroadcastBackground' '品红 #FF00FF'
    $withKey = Wait-Diagnostics 'chroma key selection keeps the output HWND' {
        param($s) $s.broadcastBackground -eq 'Magenta' -and $s.broadcastWindowHandle -eq $OutputHandle
    }
    Add-Assertion 'spectrum and broadcast background settings preserve the playing output' $true @{
        spectrumEnabled = $noSpectrum.spectrumEnabled; background = $withKey.broadcastBackground; hwnd = $withKey.broadcastWindowHandle
    }
}

function Get-BroadcastTrace([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return }
    foreach ($line in Get-Content -LiteralPath $Path) {
        ConvertFrom-Json -InputObject $line -ErrorAction SilentlyContinue
    }
}

function Test-BroadcastPlayback([object]$Player, [object]$Desktop, [object]$Output, [string]$TracePath) {
    $title = (Get-Diagnostics).title
    $switchAt = [Diagnostics.Stopwatch]::GetTimestamp()
    Set-Playback $Player '' 'dynamic.wav' -State 'paused'
    Set-Playback $Player 'Short title' 'dynamic.wav' -Artist 'Different singer'
    $switched = Wait-Diagnostics 'switch from long title to a new artist and short title' {
        param($s) $s.title -eq 'Short title' -and $s.artist -eq 'Different singer' -and $s.broadcastPlayback -eq 'Playing' -and
            $s.broadcastWindowHandle -eq $Output.Hwnd
    }
    $switchEvents = @(Get-BroadcastTrace $TracePath | Where-Object {
        $_.stopwatchTimestamp -ge $switchAt -and $_.stopwatchTimestamp -le $switched.stopwatchTimestamp
    })
    $shortHold = @($switchEvents | Where-Object {
        $_.kind -eq 'MediaObserved' -and $_.state -eq 'Paused' -and $_.isTransition -and $_.title -eq $title
    })
    $unwantedStatus = @($switchEvents | Where-Object { $_.kind -eq 'BroadcastPlayback' -and $_.playback -ne 'Playing' })
    Add-Assertion 'a brief paused and untitled switch keeps the output in Playing' (
        $shortHold.Count -gt 0 -and $unwantedStatus.Count -eq 0 -and (Test-BroadcastBounds $Output (Wait-BroadcastWindow))
    ) @{ transition = $shortHold; unexpectedStatus = $unwantedStatus; output = (Wait-BroadcastWindow) }

    Set-Playback $Player 'Short title' 'dynamic.wav' -State 'paused' -Artist 'Different singer'
    $paused = Wait-Diagnostics 'confirmed pause remains on the output while the desktop window hides' {
        param($s) $s.state -eq 'Paused' -and !$s.isTransition -and !$s.visible -and !$s.preview -and !$s.capturing -and
            $s.broadcastPlayback -eq 'Paused' -and $s.broadcastWindowHandle -eq $Output.Hwnd -and
            @($s.broadcastBands | Where-Object { $_ -gt 0 }).Count -eq 0
    }
    $pausedDesktop = Find-RiffloWindow $script:rifflo $script:desktopWindowTitle -IncludeHidden
    $pausedOutput = Wait-BroadcastWindow
    Set-Playback $Player 'Reopened title' 'dynamic.wav' -Artist 'Different singer'
    $resumed = Wait-Diagnostics 'resuming draws the current title and preset spectrum in the existing output' {
        param($s) $s.visible -and $s.title -eq 'Reopened title' -and $s.broadcastPlayback -eq 'Playing' -and
            $s.broadcastWindowHandle -eq $Output.Hwnd -and @($s.broadcastBands | Where-Object { $_ -gt 0 }).Count -gt 0
    }
    Add-Assertion 'paused desktop window hides and resumes while the independent output never moves or hides' (
        !$pausedDesktop.Visible -and $pausedDesktop.Hwnd -eq $Desktop.Hwnd -and $resumed.overlayWindowHandle -eq $Desktop.Hwnd -and
        (Test-BroadcastBounds $Output $pausedOutput) -and (Test-BroadcastBounds $Output (Wait-BroadcastWindow))
    ) @{ desktop = $pausedDesktop; output = $pausedOutput; pauseMode = $paused.broadcastPlayback; resumedMode = $resumed.broadcastPlayback }

    Invoke-RiffloTray '隐藏悬浮窗'
    $hidden = Wait-Diagnostics 'hiding the desktop leaves the broadcast playing' {
        param($s) $s.manuallyHidden -and !$s.visible -and !$s.preview -and $s.broadcastPlayback -eq 'Playing' -and
            $s.broadcastWindowHandle -eq $Output.Hwnd -and @($s.broadcastBands | Where-Object { $_ -gt 0 }).Count -gt 0
    }
    Invoke-RiffloTray '恢复悬浮窗'
    Wait-Diagnostics 'tray restores only the desktop window' {
        param($s) $s.visible -and !$s.manuallyHidden -and $s.overlayWindowHandle -eq $Desktop.Hwnd
    } | Out-Null
    Add-Assertion 'manual desktop hide and restore keep the capture unchanged' (
        Test-BroadcastBounds $Output (Wait-BroadcastWindow)
    ) @{ desktopHidden = $hidden.manuallyHidden; output = (Wait-BroadcastWindow) }

    Set-Playback $Player 'Reopened title' 'dynamic.wav' -State 'stopped' -Artist 'Different singer'
    Wait-Diagnostics 'true stop returns the output to Waiting' {
        param($s) $s.state -eq 'Stopped' -and !$s.isTransition -and !$s.visible -and $s.broadcastPlayback -eq 'Waiting' -and
            $s.broadcastWindowHandle -eq $Output.Hwnd -and @($s.broadcastBands | Where-Object { $_ -gt 0 }).Count -eq 0
    } | Out-Null
    Set-Playback $Player 'Exit test' 'dynamic.wav'
    Wait-Diagnostics 'fixture plays again before removal' {
        param($s) $s.title -eq 'Exit test' -and $s.broadcastPlayback -eq 'Playing'
    } | Out-Null
    Set-Playback $Player '' 'dynamic.wav' -State 'exit' -NoWait
    if (!$Player.process.WaitForExit(7000) -or $Player.process.ExitCode -ne 0) { throw 'The playback fixture did not exit normally.' }
    Wait-Diagnostics 'removing the media session brings the output back to Waiting' {
        param($s) $s.broadcastPlayback -eq 'Waiting' -and !$s.visible -and !$s.capturing -and
            !$s.title -and $s.broadcastWindowHandle -eq $Output.Hwnd
    } | Out-Null
    Add-Assertion 'stopping and removing media return to Waiting on the original output HWND' (
        Test-BroadcastBounds $Output (Wait-BroadcastWindow)
    ) @{ output = (Wait-BroadcastWindow) }
}

function Stop-BroadcastInstance {
    Invoke-RiffloTray '退出'
    if (!$script:rifflo.WaitForExit(7000)) { throw 'The test process did not exit through its tray menu.' }
    if ($script:rifflo.ExitCode -ne 0) { throw "The test process failed with exit code $($script:rifflo.ExitCode)." }
    Remove-Item -LiteralPath $script:diagPath -ErrorAction SilentlyContinue
}

function Invoke-BroadcastVerification {
    Assert-BroadcastManifest
    $trace = Join-Path $script:tempDir 'broadcast-events.jsonl'
    $script:rifflo = Start-Rifflo -EventTracePath $trace
    $initial = Wait-Diagnostics 'fresh isolated instance starts without a player or broadcast window' {
        param($s) !$s.visible -and !$s.preview -and !$s.broadcastCaptureEnabled -and $s.broadcastWindowHandle -eq 0
    }
    Assert-BroadcastProcess

    $secondary = Start-Rifflo
    $settings = Get-ProductWindowRoot
    $preview = Wait-Observation 'idle preview HWND' {
        Find-RiffloWindow $script:rifflo 'Rifflo 外观预览'
    } { $true }
    Add-Assertion 'the same isolated profile wakes the existing settings and exits as a second instance' (
        $secondary.WaitForExit(5000) -and $secondary.ExitCode -eq 0 -and !$script:rifflo.HasExited
    ) @{ primaryPid = $script:rifflo.Id; secondaryPid = $secondary.Id; settingsPid = $settings.Current.ProcessId }

    $settingBefore = Get-BroadcastSetting $settings
    $trayBefore = Get-BroadcastTrayState
    Add-Assertion 'an empty profile starts with both broadcast controls unchecked' (
        !$settingBefore -and !$trayBefore -and $initial.broadcastBackground -eq 'Transparent'
    ) @{ settingsChecked = $settingBefore; trayChecked = $trayBefore; background = $initial.broadcastBackground }

    Set-SettingToggle $settings 'BroadcastCaptureEnabled' $true
    $waiting = Wait-BroadcastWindow
    Save-Evidence 'broadcast-placement-waiting.json' (Get-BroadcastDesktopCoverage $waiting)
    $idle = Wait-Diagnostics 'enabling capture while idle immediately shows Waiting' {
        param($s) $s.processId -eq $script:rifflo.Id -and $s.broadcastPlayback -eq 'Waiting' -and
            $s.broadcastWindowHandle -eq $waiting.Hwnd -and !$s.capturing -and !$s.visible
    }
    $trayEnabled = Get-BroadcastTrayState
    $previewEnabled = Find-RiffloWindow $script:rifflo 'Rifflo 外观预览'
    Add-Assertion 'settings creates an independently named output and updates the tray while preserving the preview' (
        $trayEnabled -and ($previewEnabled.ExtendedStyle -band 0x80) -ne 0 -and (Test-BroadcastBounds $preview $previewEnabled) -and
        $waiting.Hwnd -ne $preview.Hwnd -and $idle.processId -eq $initial.processId
    ) @{ trayChecked = $trayEnabled; preview = $previewEnabled; output = $waiting }
    $settings.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $closedSettings = Wait-Diagnostics 'closing settings hides the idle preview without hiding the broadcast' {
        param($s) !$s.settingsVisible -and !$s.preview -and !$s.visible -and !$s.capturing -and
            $s.broadcastPlayback -eq 'Waiting' -and $s.broadcastWindowHandle -eq $waiting.Hwnd
    }
    Add-Assertion 'the appearance preview still follows the settings window independently of idle broadcast' (
        Test-BroadcastBounds $waiting (Wait-BroadcastWindow)
    ) @{ settingsVisible = $closedSettings.settingsVisible; previewVisible = $closedSettings.preview; output = $waiting }

    $player = Start-PlaybackFixture 'Broadcast'
    $title = 'That Girl&Talking to the Moon (Full) — Rifflo broadcast fixture long title'
    Set-Playback $player $title 'low.wav' -Artist '4AGX'
    $live = Wait-Diagnostics 'live bands reach both windows using the same capture' {
        param($s) $s.visible -and $s.title -eq $title -and $s.spectrumMode -eq 'Live' -and $s.fftCount -gt 0 -and
            $s.broadcastPlayback -eq 'Playing' -and @($s.broadcastBands | Where-Object { $_ -gt 0 }).Count -gt 0
    }
    $desktop = Wait-BroadcastDesktopWindow $false
    Add-Assertion 'desktop and broadcast have different HWNDs and the capture remains at its waiting bounds' (
        $desktop.Hwnd -eq $live.overlayWindowHandle -and $waiting.Hwnd -ne $desktop.Hwnd -and
        (Test-BroadcastBounds $waiting (Wait-BroadcastWindow))
    ) @{ desktop = $desktop; output = $waiting; mode = $live.spectrumMode }

    Invoke-RiffloTray '设置'
    $settings = Get-ProductWindowRoot
    $enabledBeforeClick = Get-BroadcastTrayState -Click
    Wait-Diagnostics 'tray disable destroys the independent output only' {
        param($s) !$s.broadcastCaptureEnabled -and $s.broadcastWindowHandle -eq 0 -and $s.visible -and $s.capturing
    } | Out-Null
    $settingsOff = Get-BroadcastSetting $settings
    $disabledBeforeClick = Get-BroadcastTrayState -Click
    $output = Wait-BroadcastWindow
    $settingsOn = Get-BroadcastSetting $settings
    Add-Assertion 'tray toggles the output and setting on the same running process without changing desktop identity or geometry' (
        $enabledBeforeClick -and !$disabledBeforeClick -and !$settingsOff -and $settingsOn -and
        (Test-BroadcastBounds $desktop (Wait-BroadcastDesktopWindow $false))
    ) @{ desktop = $desktop; output = $output; settingsOff = $settingsOff; settingsOn = $settingsOn }

    Set-SettingToggle $settings 'PositionLocked' $true
    Set-SettingToggle $settings 'Topmost' $false
    $notTopmost = Wait-BroadcastDesktopWindow $true $false
    Set-SettingToggle $settings 'Topmost' $true
    $locked = Wait-BroadcastDesktopWindow $true
    Add-Assertion 'desktop lock and topmost remain independent of the capture window' (
        (Test-BroadcastBounds $desktop $notTopmost) -and (Test-BroadcastBounds $desktop $locked) -and
        (Test-BroadcastBounds $output (Wait-BroadcastWindow))
    ) @{ desktop = $locked; output = $output }
    $settings.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Test-BroadcastClickThrough $locked

    Invoke-RiffloTray '锁定位置并点击穿透'
    $unlocked = Wait-BroadcastDesktopWindow $false
    $point = Get-OverlayDragPoint $unlocked (Get-Diagnostics) 'title'
    if ([RiffloVerificationNative]::WindowAt($point.x, $point.y).Hwnd -ne $unlocked.Hwnd) {
        throw 'The verification desktop overlay is obscured at the drag point.'
    }
    [RiffloVerificationNative]::Drag($point.x, $point.y, 61, -41)
    $moved = Wait-Observation 'desktop window moves after unlocking' {
        Find-RiffloWindow $script:rifflo $script:desktopWindowTitle
    } {
        param($w) $w.Bounds.Left -eq $unlocked.Bounds.Left + 61 -and $w.Bounds.Top -eq $unlocked.Bounds.Top - 41
    } 5
    $savedPosition = Wait-SavedPlacement $moved
    Invoke-RiffloTray '锁定位置并点击穿透'
    $relocked = Wait-BroadcastDesktopWindow $true
    Add-Assertion 'drag and relock move only the desktop and persist its position' (
        $unlocked.Hwnd -eq $relocked.Hwnd -and (Test-BroadcastBounds $moved $relocked) -and
        (Test-BroadcastBounds $output (Wait-BroadcastWindow))
    ) @{ before = $unlocked; after = $relocked; savedPosition = $savedPosition; output = $output }

    Invoke-RiffloTray '设置'
    $settings = Get-ProductWindowRoot
    Test-BroadcastAppearance $settings $desktop.Hwnd $output.Hwnd $player
    $settings.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $output = Wait-BroadcastWindow
    Assert-BroadcastKeyNotVisibleOnDesktop $output 'after the settings are closed'

    Test-BroadcastPlayback $player $desktop $output $trace
    $previousPid = $script:rifflo.Id
    Stop-BroadcastInstance
    Copy-Item -LiteralPath $trace -Destination (Join-Path $EvidenceDirectory 'broadcast-events.jsonl')
    $saved = Read-JsonSnapshot $script:settingsPath
    $script:rifflo = Start-Rifflo
    $restored = Wait-BroadcastWindow
    $restoredIdle = Wait-Diagnostics 'restart restores output while no player is started' {
        param($s) $s.processId -eq $script:rifflo.Id -and $s.broadcastPlayback -eq 'Waiting' -and !$s.visible -and
            !$s.capturing -and $s.positionLocked -and !$s.liveCaptureEnabled -and $s.broadcastBackground -eq 'Magenta'
    }
    Assert-BroadcastKeyNotVisibleOnDesktop $restored 'after restart'
    Assert-BroadcastProcess
    Add-Assertion 'enabled output restarts idle with stable class, title and pixel size before media starts' (
        $restoredIdle.processId -ne $previousPid -and $saved.broadcastCaptureEnabled -and
        $restored.Title -eq $output.Title -and $restored.ClassName -eq $output.ClassName -and
        ($restored.Bounds.Right - $restored.Bounds.Left) -eq ($output.Bounds.Right - $output.Bounds.Left) -and
        ($restored.Bounds.Bottom - $restored.Bounds.Top) -eq ($output.Bounds.Bottom - $output.Bounds.Top)
    ) @{ previousPid = $previousPid; previous = $output; restored = $restored; saved = $saved }

    $restartedPlayer = Start-PlaybackFixture 'BroadcastAfterRestart'
    Set-Playback $restartedPlayer 'After restart' 'low.wav'
    Wait-Diagnostics 'restored idle output resumes on the same new-process HWND' {
        param($s) $s.title -eq 'After restart' -and $s.broadcastPlayback -eq 'Playing' -and
            $s.broadcastWindowHandle -eq $restored.Hwnd -and $s.spectrumMode -eq 'ManualPreset'
    } | Out-Null
    $restoredDesktop = Wait-BroadcastDesktopWindow $true
    Add-Assertion 'saved desktop position and capture share survive restart independently' (
        $saved.position.x -eq $restoredDesktop.Bounds.Left -and $saved.position.y -eq $restoredDesktop.Bounds.Top -and
        (Test-BroadcastBounds $restored (Wait-BroadcastWindow))
    ) @{ desktop = $restoredDesktop; output = $restored }

    Invoke-RiffloTray '设置'
    $settings = Get-ProductWindowRoot
    Set-SettingToggle $settings 'BroadcastCaptureEnabled' $false
    $settings.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Stop-BroadcastInstance
    $script:rifflo = Start-Rifflo
    $disabled = Wait-Diagnostics 'an explicit off selection survives another restart' {
        param($s) $s.processId -eq $script:rifflo.Id -and !$s.broadcastCaptureEnabled -and $s.broadcastWindowHandle -eq 0 -and
            $s.positionLocked -and !$s.liveCaptureEnabled -and $s.broadcastBackground -eq 'Magenta'
    }
    $missing = Find-RiffloWindow $script:rifflo $script:broadcastWindowTitle -IncludeHidden
    Add-Assertion 'disabled broadcast never creates an output HWND after restart and still preserves other settings' (
        $null -eq $missing
    ) @{ pid = $disabled.processId; background = $disabled.broadcastBackground; output = $missing }
    Stop-BroadcastInstance
}
