param([string]$RuntimeVersion = '8.0.34', [switch]$Audio, [switch]$InspectAura, [switch]$MobileEmulator,
    [switch]$QuickScreens, [switch]$Boards, [string]$FixtureCover, [switch]$DesktopCycle, [switch]$GameChat, [switch]$FrameTiming,
    [switch]$PhoneViewer, [switch]$DirectPhone, [switch]$GroupRecovery, [switch]$Sampling, [switch]$Steam, [switch]$Taskbar,
    [switch]$Covers, [switch]$IsolatedInput, [switch]$ChatOutbox, [switch]$Tray, [switch]$GameDirect, [switch]$GameCallCycle, [switch]$GamePlayer)
$ErrorActionPreference = 'Stop'
if ($GamePlayer) {
    if ($PSBoundParameters.Keys | Where-Object { $_ -notin 'GamePlayer','RuntimeVersion','IsolatedInput' }) {
        throw 'Run -GamePlayer separately.'
    }
    $IsolatedInput = $true
}
if ($GameCallCycle) {
    if ($PSBoundParameters.Keys | Where-Object { $_ -notin 'GameCallCycle','RuntimeVersion','IsolatedInput' }) {
        throw 'Run -GameCallCycle separately.'
    }
    # Reuse the hidden, muted, synthetic WebRTC hosts and isolate all input.
    $GameChat = $true
    $IsolatedInput = $true
}
if ($GameDirect) {
    if ($PSBoundParameters.Keys | Where-Object { $_ -notin 'GameDirect','RuntimeVersion','IsolatedInput' }) {
        throw 'Run -GameDirect separately.'
    }
    $IsolatedInput = $true
}
if ($Covers) {
    if ($PSBoundParameters.Keys | Where-Object { $_ -notin 'Covers','RuntimeVersion','IsolatedInput' }) {
        throw 'Run -Covers separately.'
    }
    $IsolatedInput = $true
}
if ($Tray -and (!$IsolatedInput -or $Audio -or $InspectAura -or $MobileEmulator -or $QuickScreens -or $Boards -or
    $GameChat -or $FrameTiming -or $PhoneViewer -or $DirectPhone -or $Sampling -or $Steam -or $Taskbar -or $ChatOutbox -or $DesktopCycle)) {
    throw 'Use -Tray only with -IsolatedInput and no other scenario.'
}
if ($ChatOutbox) {
    if ($Audio -or $InspectAura -or $QuickScreens -or $Boards -or $DesktopCycle -or $Taskbar -or
        $GameChat -or $FrameTiming -or $PhoneViewer -or $DirectPhone -or $Sampling -or $Steam) {
        throw 'Use -ChatOutbox only with the disposable Android chat fixture.'
    }
    $MobileEmulator = $true
    $IsolatedInput = $true
}
if ($Taskbar -and ($Audio -or $InspectAura -or $MobileEmulator -or $QuickScreens -or $Boards -or $DesktopCycle -or
    $GameChat -or $FrameTiming -or $PhoneViewer -or $DirectPhone -or $Sampling -or $Steam)) {
    throw 'Run -Taskbar alone. It uses only hidden fixture windows.'
}
if ($Steam -and ($Audio -or $InspectAura -or $MobileEmulator -or $QuickScreens -or $Boards -or $DesktopCycle -or
    $GameChat -or $FrameTiming -or $PhoneViewer -or $DirectPhone -or $Sampling)) {
    throw 'Run -Steam alone to ensure the test reads only the fictional libraries.'
}
if ($Sampling -and ($FrameTiming -or $MobileEmulator -or $PhoneViewer -or $DirectPhone -or $GameChat -or $DesktopCycle -or $Boards)) {
    throw 'Select only one test scenario.'
}
if ($GroupRecovery -and (!$DirectPhone -or !$IsolatedInput)) { throw 'Group recovery needs the isolated direct phone fixture.' }
if ($DirectPhone -and $PhoneViewer) { throw 'Choose standalone or assistant mode.' }
if ($PhoneViewer -or $DirectPhone) { $GameChat = $true }
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-console-' + [guid]::NewGuid().ToString('N'))
$code = Join-Path $work 'code'
New-Item -Path $code,(Join-Path $code 'Installer') -ItemType Directory -Force | Out-Null
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameConsoleChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'TrayRestoreChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameControllerChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameDirectChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SteamLibraryChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'DesktopSessionChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'TaskbarRecoveryChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PhoneLaunchChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameMobileChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PanelSizingChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'QuickLaunchChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameCoverChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GamePlayerChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'DesktopWindowChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameChatChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'HiddenCallChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameAttachmentChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'DesktopAttachmentChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PhoneViewerChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PhoneRelayChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'DirectPhoneChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GroupPhoneChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameIslandChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'FrameTimingChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WidgetSamplingChecks.cs') -Destination $code
if ($FrameTiming) {
    if ($GameChat -or $MobileEmulator -or $DesktopCycle) { throw 'Use one integration scenario at a time.' }
    & (Join-Path $PSScriptRoot 'Build-FrameScene.ps1') -Work $work
    Write-Output "Frame timing folder: $work"
}
if ($GameChat -or $FrameTiming -or $Sampling -or $Steam -or $IsolatedInput) {
    function Set-FixtureSource([string]$file, [string]$old, [string]$new) {
        $path = Join-Path $code $file
        $text = [IO.File]::ReadAllText($path)
        if (!$text.Contains($old)) { throw "Update the test fixture for $file before testing." }
        [IO.File]::WriteAllText($path, $text.Replace($old, $new))
    }
}
if ($IsolatedInput -or $FrameTiming) {
    if ($MobileEmulator -and !$ChatOutbox) { Set-FixtureSource 'MobileHost.cs' 'Name: Environment.MachineName' 'Name: "Полюс"' }
    # Keep background checks from reserving system shortcuts or using a connected gamepad.
    # Explicit fixture input delegates still drive the production polling path.
    Set-FixtureSource 'GameController.cs' 'input is null ? ReadXInput((uint)i, pad.Previous)' 'input is null ? null'
    Set-FixtureSource 'Native.cs' '[DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint handle, int id, uint mods, uint key);' 'internal static bool RegisterHotKey(nint handle, int id, uint mods, uint key) => true;'
    Set-FixtureSource 'Native.cs' '[DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint handle, int id);' 'internal static bool UnregisterHotKey(nint handle, int id) => true;'
}
& (Join-Path $PSScriptRoot 'TrayProvider.ps1') -Code $code -Tray:$Tray
if ($GamePlayer) {
    # Never focus the hidden test window on the user's desktop.
    Set-FixtureSource 'GameConsoleQuick.cs' 'AuraVolume.IsKeyboardFocusWithin;' 'FixtureVolumeFocus;'
    Set-FixtureSource 'GameConsoleMusic.cs' 'musicBridge.Read(visual, includeQueue: queue)' 'MeasurePlayerRead(visual, queue)'
    Set-FixtureSource 'GameConsoleIsland.cs' 'var foreground = Native.GetForegroundWindow();' 'var foreground = FixtureForeground ?? 0;'
    Set-FixtureSource 'GameConsoleIsland.cs' 'panel.Present();' 'panel.UpdateLayout();'
}
if ($GameDirect) {
    Set-FixtureSource 'GameConsoleIsland.cs' 'var foreground = Native.GetForegroundWindow();' 'var foreground = FixtureForeground ?? 0;'
}
if ($Tray) {
    Write-Output "Tray checks: $work"
    # Never invoke Explorer or start a real app from the test. Only the fixture
    # process may receive a request to expose its window on the private desktop.
    Set-FixtureSource 'BackgroundActivation.cs' 'GetForegroundWindow()' 'TrayRestoreChecks.Foreground()'
    Set-FixtureSource 'BackgroundActivation.cs' 'TrayActivation.Invoke(names,' 'TrayRestoreChecks.Invoke(names,'
    Set-FixtureSource 'RunningApps.cs' 'SetForegroundWindow(target)' 'TrayRestoreChecks.Focus(target)'
    Set-FixtureSource 'RunningApps.cs' 'FlashWindowEx(ref info);' '_ = info;'
    Set-FixtureSource 'RunningApps.cs' 'ShowWindowAsync(handle, restore)' 'TrayRestoreChecks.Show(handle, restore)'
    Set-FixtureSource 'BackgroundActivation.cs' 'ShowWindowAsync(handle, 4)' 'TrayRestoreChecks.Show(handle, 4)'
    Set-FixtureSource 'DockRunning.cs' 'Catalog.Launch(item)' 'TrayRestoreChecks.Launch(item)'
    Set-FixtureSource 'ClientActivation.cs' 'Process.Start(start)' 'TrayRestoreChecks.WakeClient(start)'
    Set-FixtureSource 'ClientActivation.cs' 'GetForegroundWindow()' 'TrayRestoreChecks.Foreground()'
    Set-FixtureSource 'ClientActivation.cs' 'ClientWindow(client)' 'TrayRestoreChecks.VisibleClient()'
}
if ($ChatOutbox) {
    # Inject a pause and one broken socket only into this throwaway Windows host.
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ChatOutboxChecks.cs') -Destination $code
    Set-FixtureSource 'GameConsoleChecks.cs' 'await session.CheckAndroidRemote();' 'await ChatOutboxChecks.Run();'
    Set-FixtureSource 'MobileHost.cs' 'else if (command.Kind == "wallpaper")' 'else if (command.Kind == "chat-send" && command.Text == "after") { var receipt = await Process(command, source, budget.Token).ConfigureAwait(false); if (await ChatOutboxChecks.LoseReceipt(command.RequestId).ConfigureAwait(false)) return; await WriteReply(tls, receipt, budget.Token).ConfigureAwait(false); } else if (command.Kind == "wallpaper")'
    Set-FixtureSource 'MobileHost.cs' 'else if (command.Kind == "wallpaper")' 'else if (command.Kind == "chat-send" && await ChatOutboxChecks.WithdrawBeforeProcess(command.Text).ConfigureAwait(false)) return; else if (command.Kind == "wallpaper")'
    Set-FixtureSource 'MobileChatMedia.cs' 'long offset = upload.Stream.Position;' 'long offset = upload.Stream.Position; ChatOutboxChecks.BeginUpload(offset);'
    $chunk = 'int count = (int)Math.Min(buffer.Length, file.Length - upload.Stream.Position);'
    Set-FixtureSource 'MobileChatMedia.cs' $chunk ($chunk + ' count = await ChatOutboxChecks.Checkpoint(upload.Stream.Position, count, connection).ConfigureAwait(false);')
    Set-FixtureSource 'MobileChatMedia.cs' 'PauseUpload(id, upload);' '{ PauseUpload(id, upload); ChatOutboxChecks.UploadPaused(); }'
    # Use the normal busy reply before acquiring the semaphore, and lose the
    # first queued WAV receipt only after the real messenger has stored it.
    Set-FixtureSource 'MobileChatMedia.cs' 'if (!mediaTransfers.Wait(0))' 'if (ChatOutboxChecks.MediaBusy(command.Kind, command.Media, command.PhotoId, command.RequestId) || !mediaTransfers.Wait(0))'
    Set-FixtureSource 'MobileChatMedia.cs' 'await ReplyWith(result).ConfigureAwait(false);' 'if (ChatOutboxChecks.LoseMediaReceipt(command.Kind, command.Media, command.RequestId, result)) return; await ReplyWith(result).ConfigureAwait(false);'
}
if ($Steam) {
    # Redirect both the catalog scan and square icons. A missing fixture must never fall back to Steam's registry path.
    Write-Output "Steam fixture: $work"
    Set-FixtureSource 'Catalog.cs' 'Registry.GetValue(' 'SteamLibraryChecks.GetValue('
}
if ($Sampling) {
    Write-Output "Sampling checks: $work"
    Set-FixtureSource 'WidgetMonitor.cs' 'NetworkInterface.GetAllNetworkInterfaces()' 'WidgetSamplingChecks.ReadAdapters()'
    Set-FixtureSource 'WidgetMonitor.cs' 'PdhCollectQueryData(query)' 'WidgetSamplingChecks.Collect(query, PdhCollectQueryData)'
}
if ($GameChat -or $FrameTiming) {
    # Hold the direct and group lookups before they open any sockets. Search cancellation and
    # the post-await permission check run in the actual desktop and assistant dispatchers.
    Set-FixtureSource 'LocalMessengerCalls.cs' 'using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);' 'if (HoldDialLookup is { } waitForDial) { await waitForDial(token); return null; } using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);'
    Set-FixtureSource 'LocalMessengerFiles.cs' 'string name = displayName ?? info.Name;' 'string name = displayName ?? info.Name; if (name == "fixture-slow.bin") { OrbitSession.HashStarted.TrySetResult(); await OrbitSession.AllowHash.Task.WaitAsync(token); }'
    if ($DesktopCycle) { throw 'Use one integration scenario at a time.' }
    # The fixture runs in its own project and profile. No device recording or speaker output.
    # Pace just the synthetic upload. This keeps a transfer in flight on loopback while a text and RTP arrive.
    Set-FixtureSource 'LocalMessengerFiles.cs' 'await output.WriteAsync(buffer.AsMemory(0, read), budget.Token)' 'if (item.Outgoing && item.Name == "call-transfer.bin") await Task.Delay(32, budget.Token).ConfigureAwait(false); await output.WriteAsync(buffer.AsMemory(0, read), budget.Token)'
    Set-FixtureSource 'MusicWidget.cs' 'if (exiting || preview || DesktopWorkPaused || musicViews.Count == 0)' 'if (settings.IslandPlayer.Source == "fixture-player" || exiting || preview || DesktopWorkPaused || musicViews.Count == 0)'
    Set-FixtureSource 'LocalCall.cs' 'ShowActivated = !incoming' 'ShowActivated = false, ShowInTaskbar = false, Opacity = 0'
    Set-FixtureSource 'LocalCall.cs' 'window.SourceInitialized +=' 'window.SourceInitialized += (_, _) => Native.MakeOverlayClickThrough(new WindowInteropHelper(window).Handle); window.SourceInitialized +='
    Set-FixtureSource 'LocalCallBrowser.cs' 'var browser = View.CoreWebView2;' 'var browser = View.CoreWebView2; browser.IsMuted = true;'
    Set-FixtureSource 'LocalCallBrowser.cs' 'args.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;' 'args.State = args.PermissionKind == CoreWebView2PermissionKind.Autoplay && allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;'
    Set-FixtureSource 'LocalCallBrowser.cs' 'window.Opacity = options.Opacity / 100d;' 'window.Opacity = 0;'
    Set-FixtureSource 'GameConsole.cs' 'LaunchConsoleEntry, OpenLocalChat, RefreshConsoleLibrary, Save)' 'LaunchConsoleEntry, OpenLocalChat, RefreshConsoleLibrary, Save, new AuraMusicBridge(Directory.CreateDirectory("fixture-player").FullName), new AppAudioSession(() => null))'
    Set-FixtureSource 'GameConsoleIsland.cs' 'var foreground = Native.GetForegroundWindow();' 'var foreground = FixtureForeground ?? Native.GetForegroundWindow();'
    Set-FixtureSource 'GameIsland.cs' 'this.host = host;' 'Opacity = 0; IsHitTestVisible = false; this.host = host;'
    $script = Join-Path $code 'Assets/LocalCall/call.js'
    $media = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'GameChatMedia.js') -Raw
    [IO.File]::WriteAllText($script, $media + [Environment]::NewLine + [IO.File]::ReadAllText($script))
    if ($PhoneViewer) {
        Set-FixtureSource 'MobileHost.cs' 'Name: Environment.MachineName' 'Name: "Полюс"'
        Set-FixtureSource 'GameChatChecks.cs' 'dispatchVoice: DispatchMobileVoice' 'dispatchVoice: RelayDispatchVoice'
    }
    if ($GameCallCycle) {
        # Only this throwaway build can replace app activation with a hidden child.
        # Feed its HWND to the foreground observer. Leave the user's shell untouched.
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GameCallCycleChecks.cs') -Destination $code
        Set-FixtureSource 'GameConsoleChecks.cs' 'else await desktop.CheckGameChat(args[0] == "--phone-viewer");' 'else await desktop.CheckGameCallCycle();'
        Set-FixtureSource 'GameConsoleChecks.cs' 'child.Show();' 'child.IsHitTestVisible = false; Native.MakeOverlayClickThrough(new WindowInteropHelper(child).EnsureHandle()); child.Show();'
        Set-FixtureSource 'GameConsoleChecks.cs' 'args[0] == "--mobile-window" ? 600 : 25' 'args[0] == "--mobile-window" ? 600 : 75'
        Set-FixtureSource 'GameConsole.cs' 'ActivateApp(item, launchError: ShowFailure, allowed: Current, fromConsole: true)' 'StartCycleGame(item, Current)'
        Set-FixtureSource 'GameIsland.cs' 'Show();' 'Native.MakeOverlayClickThrough(new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle()); Show();'
        Set-FixtureSource 'FullscreenMode.cs' 'ApplyForegroundWindow(Native.GetForegroundWindow())' 'ApplyForegroundWindow(gameConsole?.FixtureForeground ?? 0)'
        Set-FixtureSource 'FullscreenMode.cs' 'if (!desktopReady) return true;' 'if (!desktopReady || otherDock) return true;'
    }
    if ($GroupRecovery) {
        # Intercept the first authenticated phone JOIN at each recipient. Suppress
        # reverse JOINs so Windows cannot mask a missing retry on the phone.
        # The receivers drop the first arrival through InterceptCallsForTest.
        Set-FixtureSource 'LocalMessengerCalls.cs' 'var frame = new Frame(1, RepeatableCall,' 'if (action == ChatCallAction.Join && peer == GroupPhoneForTest) return false; var frame = new Frame(1, RepeatableCall,'
        Set-Content -LiteralPath (Join-Path $work 'group-recovery') -Value 'test'
    }
    if ($FrameTiming) {
        # The probe never becomes foreground and doesn't need system-wide shortcuts.
        Set-FixtureSource 'FullscreenMode.cs' 'ApplyForegroundWindow(Native.GetForegroundWindow())' 'ApplyForegroundWindow(gameConsole?.FixtureForeground ?? 0)'
        Set-FixtureSource 'GameConsoleQuick.cs' 'QuickGrid.Children.Clear();' 'PageRedrawsForTest++; QuickGrid.Children.Clear();'
        Set-FixtureSource 'GameConsoleWindow.xaml.cs' 'loading = false;' 'CatalogUpdatesForTest++; loading = false;'
    } else { Write-Output "Game chat checks: $work" }
}
if ($DesktopCycle -or $GameChat -or $FrameTiming) {
    if ($MobileEmulator) { throw 'Use one integration scenario at a time.' }
    # Keep the test surfaces off the user's screen. Modify only the sources in the temporary directory.
    # A fixture registration should not compete with another hidden console over the same F9 shortcuts.
    # Run the desktop cycle separately from the chat and phone scenarios.
    if ($DesktopCycle) {
        # The hidden launcher cannot become foreground. Feed its HWND to the same desktop focus logic.
        # The separate desktop-session test covers both the host's real foreground and a windowed child.
        $focus = Join-Path $code 'FullscreenMode.cs'
        $screen = [IO.File]::ReadAllText($focus)
        $probe = 'ApplyForegroundWindow(Native.GetForegroundWindow())'
        if (!$screen.Contains($probe)) { throw 'Update the hidden desktop foreground fixture first.' }
        [IO.File]::WriteAllText($focus, $screen.Replace($probe,
            'ApplyForegroundWindow(new System.Windows.Interop.WindowInteropHelper(launcher).Handle)'))
    }
    $shell = Join-Path $code 'Program.cs'
    $game = Join-Path $code 'GameConsoleWindow.xaml.cs'
    $shellSource = [IO.File]::ReadAllText($shell)
    $gameSource = [IO.File]::ReadAllText($game)
    if (!$shellSource.Contains('launcher.Activate();') -or !$gameSource.Contains('if (!IsVisible) Show();') -or
        !$gameSource.Contains('        Activate();')) { throw 'Update the hidden-window test first.' }
    [IO.File]::WriteAllText($shell, $shellSource.Replace('launcher.Activate();', 'launcher.UpdateLayout();'))
    $gameSource = $gameSource.Replace('if (!IsVisible) Show();',
        'if (!IsVisible) { ShowActivated = false; ShowInTaskbar = false; Opacity = 0; Native.MakeOverlayClickThrough(new WindowInteropHelper(this).EnsureHandle()); Show(); }')
    [IO.File]::WriteAllText($game, $gameSource.Replace('        Activate();', '        UpdateLayout();'))
}
$project = Join-Path $code 'Orbit.csproj'
$settings = @('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:SelfContained=true','-p:Configuration=Release','-p:StartupObject=Orbit.GameConsoleChecks')
$packages = Join-Path $root 'artifacts/packages'
dotnet restore $project @settings --packages $packages --source $packages
if ($LASTEXITCODE) { throw 'Build a game preview to cache its runtime and packages first.' }
dotnet build $project @settings --no-restore
if ($LASTEXITCODE) { throw 'Failed to build game console checks.' }
$exe = Join-Path $code 'bin/Release/net8.0-windows10.0.19041.0/win-x64/Orbit.exe'
$out = Join-Path $work 'output.txt'
$errors = Join-Path $work 'errors.txt'
$mode = @('--check-window')
if ($QuickScreens) {
    $mode += '--quick-screens'
    if ($FixtureCover) { Copy-Item -LiteralPath $FixtureCover -Destination (Join-Path $work 'fixture-cover.png') }
    Write-Output "Quick launch screenshots: $work"
}
if ($Boards) {
    $mode = @('--boards')
    if ($FixtureCover) { Copy-Item -LiteralPath $FixtureCover -Destination (Join-Path $work 'fixture-cover.png') }
    Write-Output "Board checks: $work"
}
if ($Audio) { $mode += '--check-audio' }
if ($InspectAura) { $mode += '--inspect-aura' }
if ($MobileEmulator) { $mode = @('--mobile-emulator') }
if ($DesktopCycle) { $mode = @('--desktop-windows') }
if ($GameChat) {
    $mode = @('--game-chat')
    if ($FixtureCover) { Copy-Item -LiteralPath $FixtureCover -Destination (Join-Path $work 'fixture-cover.png') }
}
if ($FrameTiming) { $mode = @('--frame-timing') }
if ($Covers) {
    Write-Output "Cover checks: $work"
    $mode = @('--covers')
}
if ($GameDirect) { $mode = @('--game-direct') }
if ($GamePlayer) { $mode = @('--game-player') }
if ($Sampling) { $mode = @('--sampling') }
if ($Steam) { $mode = @('--steam') }
if ($Taskbar) { $mode = @('--taskbar') }
if ($Tray) { $mode = @('--tray') }
if ($PhoneViewer) { $mode = @('--phone-viewer') }
if ($DirectPhone) { $mode = @('--direct-phone') }
$test = Start-Process -FilePath $exe -ArgumentList $mode -WorkingDirectory $work -PassThru -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $errors
if ($MobileEmulator -or $PhoneViewer -or $DirectPhone) {
    Write-Output "Android emulator fixture directory: $work"
    return
}
$timeout = if ($FrameTiming) { 130000 } elseif ($GameChat) { 115000 } else { 60000 }
if (!$test.WaitForExit($timeout)) { throw "Game console checks timed out in $work" }
Get-Content -LiteralPath $out,$errors
if ($test.ExitCode) { throw "Game console checks failed in $work" }
