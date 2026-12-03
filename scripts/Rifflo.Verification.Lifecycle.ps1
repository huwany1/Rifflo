function Invoke-RiffloStartupCancellationVerification {
    $previousSettings = $script:settingsPath
    $previousDiagnostics = $script:diagPath
    $directory = [IO.Directory]::CreateDirectory((Join-Path $script:tempDir 'startup-cancellation')).FullName
    $script:settingsPath = Join-Path $directory 'settings.json'
    $script:diagPath = Join-Path $directory 'diagnostics.json'
    $reader = $null
    try {
        [IO.File]::WriteAllText($script:settingsPath, '{"animationFrameRate":60}')
        $reader = [IO.File]::Open($script:settingsPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
        $first = Start-Rifflo
        $dialog = Wait-Observation 'startup settings read error' {
            [RiffloVerificationNative]::Windows($first.Id) | Where-Object { $_.Visible -and $_.ClassName -eq '#32770' } |
                Select-Object -First 1
        } { $true } 5

        $replacement = Start-Rifflo
        $waited = !$replacement.WaitForExit(1200)
        $reader.Dispose()
        if (![RiffloVerificationNative]::RequestWindowClose($dialog.Hwnd, $first.Id) -or !$first.WaitForExit(5000) -or $first.ExitCode -ne 1) {
            throw 'The first launch did not exit after cancelling settings recovery.'
        }
        if (!$waited) { throw "The second launch exited with code $($replacement.ExitCode) before settings recovery was cancelled." }
        $ready = Wait-Diagnostics 'second launch takes over after startup is cancelled' {
            param($s) $s.processId -eq $replacement.Id -and $s.animationFrameRate -eq 60
        } 5
        Add-Assertion 'a launch during settings recovery waits and takes over after cancellation' $true @{
            cancelledExitCode = $first.ExitCode; replacementPid = $ready.processId; frameRate = $ready.animationFrameRate
        }
        if ([RiffloVerificationNative]::RequestWpfSessionEnd($replacement.Id) -eq 0 -or !$replacement.WaitForExit(3000)) {
            Stop-TestProcess $replacement
        }
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
        $script:settingsPath = $previousSettings
        $script:diagPath = $previousDiagnostics
    }
}

function Invoke-RiffloInterruptedHandoffVerification {
    $previousSettings = $script:settingsPath
    $previousDiagnostics = $script:diagPath
    $directory = [IO.Directory]::CreateDirectory((Join-Path $script:tempDir 'interrupted-handoff')).FullName
    $script:settingsPath = Join-Path $directory 'settings.json'
    $script:diagPath = Join-Path $directory 'diagnostics.json'
    $owner = $handoff = $busy = $activation = $null
    $ownsOwner = $ownsHandoff = $false
    try {
        [IO.File]::WriteAllText($script:settingsPath, '{"animationFrameRate":60}')
        $name = Get-IsolatedInstanceName
        $first = Start-Rifflo
        Wait-Diagnostics 'first instance starts for interrupted handoff' {
            param($s) $s.processId -eq $first.Id
        } 5 | Out-Null
        $opening = Start-Rifflo
        if (!$opening.WaitForExit(5000) -or $opening.ExitCode -ne 0) {
            throw 'Second launch failed to activate the ready instance for the handoff check.'
        }
        Wait-Diagnostics 'existing instance opens settings on activation' {
            param($s) $s.processId -eq $first.Id -and $s.settingsVisible
        } 5 | Out-Null

        $owner = [Threading.Mutex]::OpenExisting($name)
        $busy = [Threading.EventWaitHandle]::OpenExisting("$name.Exiting")
        $activation = [Threading.EventWaitHandle]::OpenExisting("$name.Settings")
        if ($busy.WaitOne(0)) { throw 'The first instance did not signal that it was ready.' }
        $first.Kill()
        if (!$first.WaitForExit(5000)) { throw 'The isolated first instance did not terminate.' }

        $handoff = [Threading.Mutex]::new($false, "$name.Handoff")
        $ownsHandoff = $handoff.WaitOne(0)
        if (!$ownsHandoff) { throw 'The test could not take the isolated handoff mutex.' }
        $abandoned = $false
        try { $ownsOwner = $owner.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $ownsOwner = $abandoned = $true }
        if (!$abandoned) { throw 'The original instance did not leave the expected abandoned profile mutex.' }

        # Simulate a launch paused between taking the abandoned mutex and signalling startup.
        $replacement = Start-Rifflo
        if ($activation.WaitOne(1200) -or $replacement.HasExited) {
            throw 'A concurrent launch sent activation while the replacement was claiming the abandoned instance.'
        }

        $null = $busy.Set()
        $handoff.ReleaseMutex()
        $ownsHandoff = $false
        if ($activation.WaitOne(300) -or $replacement.HasExited) {
            throw 'A concurrent launch failed to wait while the replacement was busy.'
        }
        $owner.ReleaseMutex()
        $ownsOwner = $false
        $ready = Wait-Diagnostics 'concurrent launch takes over after the interrupted handoff' {
            param($s) $s.processId -eq $replacement.Id -and $s.animationFrameRate -eq 60
        } 5
        Add-Assertion 'concurrent launches keep the request after an abnormal exit' $true @{
            previousPid = $first.Id; activationExitCode = $opening.ExitCode
            replacementPid = $ready.processId; frameRate = $ready.animationFrameRate
        }
        if ([RiffloVerificationNative]::RequestWpfSessionEnd($replacement.Id) -eq 0 -or !$replacement.WaitForExit(3000)) {
            Stop-TestProcess $replacement
        }
    } finally {
        if ($ownsOwner) { $owner.ReleaseMutex() }
        if ($ownsHandoff) { $handoff.ReleaseMutex() }
        foreach ($handle in @($owner, $handoff, $busy, $activation)) {
            if ($null -ne $handle) { $handle.Dispose() }
        }
        $script:settingsPath = $previousSettings
        $script:diagPath = $previousDiagnostics
    }
}
