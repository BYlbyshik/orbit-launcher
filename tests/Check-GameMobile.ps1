# Requires a disposable Android emulator at the Orbit pairing screen, portrait
# orientation with auto-rotate off. Only -CheckForget clears the test pairing after revocation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Serial,
    [string]$Adb = 'adb',
    [int]$AdbPort = 5037,
    [switch]$ImLauncher,
    [switch]$PanelSizing,
    [switch]$PhoneViewer,
    [switch]$PhoneRelay,
    [switch]$DirectPhone,
    [switch]$GroupRecovery,
    [switch]$AllowVirtualNetworkLoss,
    [switch]$ChatOutbox,
    [switch]$OutboxRestart,
    [switch]$ChatFileProvider,
    [switch]$AssistantMedia,
    [switch]$SyntheticVoiceDraft,
    [switch]$AllowEmulatorProjection,
    [switch]$VirtualCameras,
    [switch]$Isolated,
    [switch]$PhoneRestart,
    [switch]$CheckForget,
    [switch]$Speaker,
    [switch]$Screenshots
)
$ErrorActionPreference = 'Stop'
if ($GroupRecovery) {
    if (!$Isolated -or !$AllowVirtualNetworkLoss -or !$VirtualCameras -or $PhoneViewer -or $PhoneRelay -or $ImLauncher -or $ChatOutbox -or $PanelSizing) {
        throw 'Use -GroupRecovery -Isolated -VirtualCameras -AllowVirtualNetworkLoss on an empty OrbitPanel28 emulator.'
    }
    $DirectPhone = $true
}
if ($PhoneRelay) {
    if (!$Isolated -or !$VirtualCameras -or !$AllowEmulatorProjection -or $PhoneRestart -or $Speaker -or $DirectPhone) {
        throw 'Use -PhoneRelay -Isolated -VirtualCameras -AllowEmulatorProjection only on an empty OrbitPanel28 emulator.'
    }
    $PhoneViewer = $true
}
if ($PanelSizing -and (!$Isolated -or $ChatOutbox -or $DirectPhone -or $PhoneViewer -or $ImLauncher)) {
    throw 'Use -PanelSizing -Isolated on a disposable phone.'
}
if ($OutboxRestart -and (!$Isolated -or !$ChatOutbox -or !$ChatFileProvider)) {
    throw 'Use -OutboxRestart only with -Isolated -ChatOutbox -ChatFileProvider on an empty emulator.'
}
if ($AssistantMedia -and (!$Isolated -or !$ChatOutbox -or !$ChatFileProvider -or $OutboxRestart -or $SyntheticVoiceDraft)) {
    throw 'Use -AssistantMedia -Isolated -ChatOutbox -ChatFileProvider as a separate media test.'
}
if ($ChatFileProvider -and !$ChatOutbox) { throw 'Use -ChatFileProvider only with the disposable outbox fixture.' }
if ($SyntheticVoiceDraft -and !$ChatOutbox) { throw 'Use -SyntheticVoiceDraft only with -ChatOutbox and host audio disabled.' }
if ($ChatOutbox -and (!$Isolated -or $PhoneViewer -or $DirectPhone -or $ImLauncher)) {
    throw 'Use -ChatOutbox -Isolated on an empty Android test emulator.'
}
if ($Speaker -and (!$Isolated -or !$PhoneViewer)) {
    throw 'The speaker test requires -PhoneViewer -Isolated.'
}
if ($PhoneRestart -and (!$Isolated -or !$PhoneViewer)) {
    throw 'The restart test requires -PhoneViewer -Isolated on a disposable Android emulator.'
}
if ($VirtualCameras -and !$DirectPhone -and !$PhoneRelay) { throw 'Virtual camera checks require a media fixture.' }
if ($DirectPhone -and (!$Isolated -or (!$GroupRecovery -and !$AllowEmulatorProjection) -or $PhoneViewer -or $ImLauncher)) {
    throw 'Use -DirectPhone -Isolated -AllowEmulatorProjection only on an empty Android 14 test emulator.'
}
$package = if ($Isolated) { 'dev.orbit.launcher.mobile.preview' } else { 'dev.orbit.launcher.mobile' }
$work = $null
$remote = '/sdcard/orbit-emulator-' + [guid]::NewGuid().ToString('N') + '.xml'
function Invoke-OrbitEmulator {
    & $Adb -P $AdbPort -s $Serial @args
    if ($LASTEXITCODE) { throw 'Android emulator command failed.' }
}
if ($Serial -notmatch '^(emulator-|127\.0\.0\.1:)\d+$' -or
    (Invoke-OrbitEmulator shell getprop ro.kernel.qemu) -ne '1') { throw 'Specify a disposable local emulator.' }
if ($CheckForget -and (!$Isolated -or $PhoneViewer -or $PhoneRelay -or $ChatOutbox -or $DirectPhone -or
    $PanelSizing -or $package -ne 'dev.orbit.launcher.mobile.preview' -or
    (Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -ne 'OrbitPanel28')) {
    throw 'Only the disposable OrbitPanel28 launch and revocation fixture can forget its own PC.'
}
if (($PhoneRelay -or $AssistantMedia) -and ((Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -ne 'OrbitPanel28' -or
    (Invoke-OrbitEmulator shell getprop ro.build.version.sdk) -ne '34' -or
    (Invoke-OrbitEmulator shell getprop vendor.qemu.sf.fake_camera) -ne 'both')) {
    throw 'Require isolated OrbitPanel28 running Android 14 with both emulated cameras.'
}
if ($AssistantMedia -and (!((Invoke-OrbitEmulator shell dumpsys package $package) -match 'android.permission.CAMERA: granted=true') -or
    @((Invoke-OrbitEmulator shell pm list packages dev.orbit.test.chatpicker)) -notcontains 'package:dev.orbit.test.chatpicker')) {
    throw 'Use an isolated APK with camera permission and the synthetic chat picker on OrbitPanel28 with -no-audio.'
}
if ($PhoneRelay) {
    $permissions = Invoke-OrbitEmulator shell dumpsys package $package
    foreach ($permission in 'CAMERA','RECORD_AUDIO') {
        if (!($permissions -match "android.permission.${permission}: granted=true")) {
            throw "Install the isolated APK with -g on the disposable emulator before the relay test. Missing $permission."
        }
    }
}
if ($SyntheticVoiceDraft -and ((Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -ne 'OrbitChatRecovery34' -or
    !((Invoke-OrbitEmulator shell dumpsys package $package) -match 'android.permission.RECORD_AUDIO: granted=true'))) {
    throw 'Use a disposable OrbitChatRecovery34 AVD with -no-audio, a synthetic microphone and an isolated APK installed with -g.'
}
if ((Invoke-OrbitEmulator shell settings get system user_rotation) -ne '0' -or
    (Invoke-OrbitEmulator shell settings get system accelerometer_rotation) -ne '0') {
    throw 'Set portrait orientation and disable auto-rotate in the test emulator.'
}

function Read-OrbitScreen([string]$Owner = $package) {
    # The window may change between an input event and the accessibility
    # snapshot. Retry the read inside Find-OrbitControl, never repeat a tap.
    $dump = & $Adb -P $AdbPort -s $Serial shell uiautomator dump $remote
    if ($LASTEXITCODE -or $dump -notmatch 'dumped to:') { return }
    [xml]$tree = Invoke-OrbitEmulator shell cat $remote
    $tree.SelectNodes('//node') | Where-Object { $_.package -eq $Owner }
}
function Find-OrbitControl([string]$Label, [string]$Enabled = 'true', [int]$Seconds = 24) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $node = Read-OrbitScreen | Where-Object {
            ($_.text -eq $Label -or $_.'content-desc' -eq $Label) -and $_.enabled -eq $Enabled
        } | Select-Object -First 1
        if ($node) { return $node }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
    throw "Android control missing: $Label ($Enabled)"
}
function Tap-OrbitControl($Node, [string]$Owner = $package) {
    if ($Node.package -ne $Owner -or $Node.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') {
        throw 'Unexpected Android screen.'
    }
    $x = [int](([int]$Matches[1] + [int]$Matches[3]) / 2)
    $y = [int](([int]$Matches[2] + [int]$Matches[4]) / 2)
    Invoke-OrbitEmulator shell input tap $x $y
}
function Save-OrbitRemote([string]$Name) {
    if (!$Screenshots) { return }
    $null = Find-OrbitControl 'Войти на сервер Плато'
    $image = "/sdcard/$Name.png"
    Invoke-OrbitEmulator shell screencap -p $image
    Invoke-OrbitEmulator pull $image (Join-Path $work "$Name.png") | Out-Null
}
function Save-OrbitViewer([string]$Name) {
    if (!$Screenshots) { return }
    $image = "/sdcard/viewer-$Name.png"
    $local = Join-Path $work "viewer-$Name.png"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Invoke-OrbitEmulator shell screencap -p $image
        Invoke-OrbitEmulator pull $image $local | Out-Null
        if ((Get-Item -LiteralPath $local).Length -lt 9000) { throw 'Enable rendering in the disposable emulator before taking screenshots.' }
        if ($Name -notin 'expanded','camera','direct') { return }
        # The synthetic feeds are teal and pink. Check pixels arriving on Android,
        # since a successful sender-side track replacement does not prove delivery.
        Add-Type -AssemblyName System.Drawing
        $frame = [System.Drawing.Bitmap]::new($local)
        try {
            $matchesFeed = 0
            $row = if ($Name -eq 'direct') { .4 } else { .56 }
            foreach ($x in 40,45,50,55,60) {
                $c = $frame.GetPixel([int]($frame.Width * $x / 100), [int]($frame.Height * $row))
                if (($Name -eq 'camera' -and $c.R -gt $c.G + 40) -or
                    ($Name -ne 'camera' -and $c.G -gt $c.R + 40)) { $matchesFeed++ }
            }
            if ($matchesFeed -ge 3) { return }
        } finally { $frame.Dispose() }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt 10)
    throw "Android did not render the selected feed ($Name)"
}
function Wait-OrbitMarker([string]$Name) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $limit = if ($GroupRecovery) { 65 } elseif ($OutboxRestart -or $PhoneRelay -or $AssistantMedia) { 45 } else { 24 }
    $path = Join-Path $work $Name
    while (!(Test-Path -LiteralPath $path) -or !(Get-Item -LiteralPath $path).Length) {
        $errors = Join-Path $work 'errors.txt'
        if (($DirectPhone -or $ChatOutbox -or $PanelSizing -or $PhoneRelay) -and (Test-Path -LiteralPath $errors) -and (Get-Item -LiteralPath $errors).Length) {
            throw (Get-Content -LiteralPath $errors -Raw)
        }
        if ($clock.Elapsed.TotalSeconds -gt $limit) {
            Get-Content -LiteralPath (Join-Path $work 'errors.txt')
            throw "Timed out waiting for $Name"
        }
        Start-Sleep -Milliseconds 150
    }
}
function Confirm-OrbitVirtualProjection {
    if (!$Isolated -or !$AllowEmulatorProjection -or (!$DirectPhone -and !$PhoneRelay) -or
        $package -ne 'dev.orbit.launcher.mobile.preview' -or
        (Invoke-OrbitEmulator shell getprop ro.kernel.qemu) -ne '1' -or
        (Invoke-OrbitEmulator shell getprop ro.build.version.sdk) -ne '34') {
        throw 'Only the disposable Android 14 test image may be shared.'
    }
    # AOSP ATD uses SlimMediaProjectionPermissionActivity and omits the app
    # label. Validate both the system component and its exact consent title.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $prompt = @()
    do {
        Start-Sleep -Milliseconds 250
        $focus = Invoke-OrbitEmulator shell dumpsys window | Select-String 'mCurrentFocus='
        $slim = $focus -match 'com\.android\.fakesystemapp/com\.android\.fakesystemapp\.systemui\.SlimMediaProjectionPermissionActivity'
        if (!$slim -and !($focus -match 'com\.android\.systemui/.*MediaProjectionPermissionActivity')) { continue }
        $owner = if ($slim) { 'com.android.fakesystemapp' } else { 'com.android.systemui' }
        $prompt = @(Read-OrbitScreen $owner)
        if ($prompt.Count) { break }
    } while ($clock.Elapsed.TotalSeconds -lt 12)
    if (!$prompt.Count) { throw 'Android projection consent window did not appear.' }
    $allow = $prompt | Where-Object {
        $_.'resource-id' -eq 'android:id/button1' -and $_.text -eq 'Start now' -and $_.enabled -eq 'true'
    } | Select-Object -First 1
    $expected = if ($slim) { $prompt.text -contains 'Start recording or casting?' } else { $prompt.text -match 'Orbit Preview' }
    if (!$allow -or !$expected) { throw 'Unexpected MediaProjection prompt.' }
    Tap-OrbitControl $allow $owner
}
function Set-OrbitMarker([string]$Name) {
    Set-Content -LiteralPath (Join-Path $work $Name) -Value 'ok'
}
try {
    $null = Find-OrbitControl 'Код Orbit'
    if ($DirectPhone) {
        . (Join-Path $PSScriptRoot 'DirectPhone.ps1')
        return
    }
    if ($PhoneViewer -and $ImLauncher) { throw 'Use one scenario at a time.' }
    $result = & (Join-Path $PSScriptRoot 'Check-GameConsole.ps1') -MobileEmulator:(!$PhoneViewer) -PhoneViewer:$PhoneViewer -ChatOutbox:$ChatOutbox -IsolatedInput
    if ($result[-1] -notmatch '^Android emulator fixture directory: (.+)$') { throw 'No emulator host.' }
    $work = $Matches[1]
    if ($ChatOutbox) { Write-Output "Android chat outbox: $work" }
    if ($PanelSizing) { Write-Output "Android sizing: $work" }
    if ($ImLauncher) { Write-Output "Android controller: $work" }
    if ($PhoneViewer) { Write-Output "Android viewer: $work" }
    Wait-OrbitMarker 'invite-code'
    $code = Get-Content -LiteralPath (Join-Path $work 'invite-code') -Raw
    if ($code -notmatch '^orbit-mobile1:[A-Za-z0-9+/]+=*$') { throw 'Unexpected invitation format.' }
    Tap-OrbitControl (Find-OrbitControl 'Код Orbit')
    Start-Sleep -Milliseconds 450
    Invoke-OrbitEmulator shell input text $code
    if (Invoke-OrbitEmulator shell dumpsys input_method | Select-String 'mInputShown=true') {
        Invoke-OrbitEmulator shell input keyevent 4
    }
    Tap-OrbitControl (Find-OrbitControl 'Подключиться')
    Wait-OrbitMarker 'comparison'
    $digits = (Get-Content -LiteralPath (Join-Path $work 'comparison') -Raw) -replace '\D',''
    if ($digits.Length -ne 6 -or !(Read-OrbitScreen | Where-Object { ($_.text -replace '\D','') -eq $digits })) {
        throw 'Comparison failed. No device approved.'
    }
    if ($PhoneRestart) { Set-OrbitMarker 'restart-app' }
    if ($PhoneRelay) { Set-OrbitMarker 'phone-relay' }
    if ($PanelSizing) { Set-OrbitMarker 'panel-sizing' }
    if ($Speaker) { Set-OrbitMarker 'speaker-test' }
    if ($SyntheticVoiceDraft) { Set-OrbitMarker 'voice-draft' }
    if ($AssistantMedia) { Set-OrbitMarker 'assistant-media' }
    if ($OutboxRestart) { Set-OrbitMarker 'outbox-restart' }
    Set-OrbitMarker 'approve'
    Wait-OrbitMarker 'paired'
    if ($PanelSizing) {
        . (Join-Path $PSScriptRoot 'PanelSizing.ps1')
        return
    }
    if ($ChatOutbox) {
        . (Join-Path $PSScriptRoot 'ChatOutbox.ps1')
        return
    }
    if ($PhoneViewer) {
        try {
            Tap-OrbitControl (Find-OrbitControl 'В разговоре · Полярная станция')
            Tap-OrbitControl (Find-OrbitControl 'Звук на телефоне')
            if ($Speaker) {
                Wait-OrbitMarker 'speaker-active'
                $talking = Find-OrbitControl "Говорит · Мира`nЗвук на телефоне"
                Save-OrbitViewer 'speaker'
                Set-OrbitMarker 'speaker-seen'
                Wait-OrbitMarker 'speaker-cleared'
                $quiet = Find-OrbitControl "В разговоре`nЗвук на телефоне"
                if ($quiet.bounds -ne $talking.bounds) { throw 'Speaker change moved the call controls.' }
                Write-Output 'Assistant showed the active participant, then cleared the name.'
            }
            Wait-OrbitMarker 'sources'
            Tap-OrbitControl (Find-OrbitControl 'Включить микрофон телефона')
            Wait-OrbitMarker 'input-on'
            if ($PhoneRestart) {
                # Abrupt loss of the disposable preview while live. Keep the paired profile.
                $null = Find-OrbitControl 'Выключить микрофон телефона'
                Invoke-OrbitEmulator shell am force-stop dev.orbit.launcher.mobile.preview
                Wait-OrbitMarker 'returned-muted'
                Invoke-OrbitEmulator shell am start -n dev.orbit.launcher.mobile.preview/.MainActivity | Out-Null
                Tap-OrbitControl (Find-OrbitControl 'В разговоре · Полярная станция')
                $null = Find-OrbitControl 'Включить микрофон ПК'
                Tap-OrbitControl (Find-OrbitControl 'Звук на телефоне')
                Wait-OrbitMarker 'moved-back'
                $null = Find-OrbitControl 'Включить микрофон телефона'
                Tap-OrbitControl (Find-OrbitControl 'Вернуть звук на ПК')
                Wait-OrbitMarker 'passed'
                Get-Content -LiteralPath (Join-Path $work 'output.txt') | Select-Object -Last 1
                return
            }
            Tap-OrbitControl (Find-OrbitControl 'Выключить микрофон телефона')
            Wait-OrbitMarker 'input-off'
            if ($PhoneRelay) {
                . (Join-Path $PSScriptRoot 'PhoneRelay.ps1')
                return
            }
            Tap-OrbitControl (Find-OrbitControl 'Видео участников · 2')
            $share = Find-OrbitControl 'Экран · Мира'
            Save-OrbitViewer 'sources'
            Tap-OrbitControl $share
            Wait-OrbitMarker 'screen'
            Tap-OrbitControl (Find-OrbitControl 'Развернуть')
            Invoke-OrbitEmulator shell settings put system user_rotation 1
            Start-Sleep -Seconds 2
            $null = Find-OrbitControl 'Свернуть'
            Save-OrbitViewer 'expanded'
            Tap-OrbitControl (Find-OrbitControl 'Сменить источник видео')
            Tap-OrbitControl (Find-OrbitControl 'Камера · Никита')
            Wait-OrbitMarker 'camera'
            Start-Sleep -Seconds 1
            Save-OrbitViewer 'camera'
            Set-OrbitMarker 'stop-camera'
            Wait-OrbitMarker 'stopped'
            Invoke-OrbitEmulator shell settings put system user_rotation 0
            Tap-OrbitControl (Find-OrbitControl 'Видео участников · 2')
            Tap-OrbitControl (Find-OrbitControl 'Экран · Мира')
            Wait-OrbitMarker 'resumed'
            Set-OrbitMarker 'lose-status'
            Wait-OrbitMarker 'status-lost'
            $null = Find-OrbitControl 'Отключить звук телефона'
            $null = Find-OrbitControl 'Микрофон телефона выключен'
            $null = Find-OrbitControl 'Завершить звонок' 'false'
            $retry = Find-OrbitControl 'Повторить'
            Save-OrbitViewer 'recover'
            Set-OrbitMarker 'resume-status'
            Tap-OrbitControl $retry
            $null = Find-OrbitControl 'Включить микрофон телефона'
            if (Read-OrbitScreen | Where-Object { $_.text -eq 'Скрыть видео' }) { throw 'Video resumed without user action' }
            Tap-OrbitControl (Find-OrbitControl 'Видео участников · 2')
            Tap-OrbitControl (Find-OrbitControl 'Экран · Мира')
            Wait-OrbitMarker 'watch-again'
            $hide = Find-OrbitControl 'Скрыть видео'
            Save-OrbitViewer 'screen'
            Tap-OrbitControl $hide
            Wait-OrbitMarker 'hidden'
            Tap-OrbitControl (Find-OrbitControl 'Видео участников · 2')
            Tap-OrbitControl (Find-OrbitControl 'Экран · Мира')
            Wait-OrbitMarker 'revoked'
            $null = Find-OrbitControl 'Вернуть звук на ПК'
            Start-Sleep -Seconds 3
            if (Read-OrbitScreen | Where-Object { $_.text -match 'Скрыть видео|Видео участников|Развернуть|камеру телефона' }) {
                throw 'Viewer controls survived revocation'
            }
            Tap-OrbitControl (Find-OrbitControl 'Вернуть звук на ПК')
            Set-OrbitMarker 'finish'
            Wait-OrbitMarker 'passed'
            Get-Content -LiteralPath (Join-Path $work 'output.txt') |Select-Object -Last 2
        }
        finally { if (!(Test-Path -LiteralPath (Join-Path $work 'passed'))) { Set-OrbitMarker 'cancel' } }
        return
    }
    Tap-OrbitControl (Find-OrbitControl 'Запустить Перигей')
    Wait-OrbitMarker 'handle.txt'
    $null = Find-OrbitControl 'Запускается Перигей' 'false'
    Set-OrbitMarker 'ready'
    Wait-OrbitMarker 'minimized'
    $null = Find-OrbitControl 'Продолжить Перигей'
    Invoke-OrbitEmulator shell settings put system user_rotation 1
    Start-Sleep -Seconds 1
    $wide = Find-OrbitControl 'Продолжить Перигей'
    if ($wide.bounds -notmatch '^\[(\d+),\d+\]\[(\d+),\d+\]$' -or
        ([int]$Matches[2] - [int]$Matches[1]) -lt 250) { throw 'Expected the wide test layout.' }
    Tap-OrbitControl $wide
    Wait-OrbitMarker 'restored'
    Write-Output 'Pairing, launch, rotation and restore of the same test window passed.'
    Set-OrbitMarker 'disconnect'
    Wait-OrbitMarker 'offline'
    $null = Find-OrbitControl 'Перигей · нет связи с ПК' 'false'
    Set-OrbitMarker 'restart'
    Wait-OrbitMarker 'recovered'
    $null = Find-OrbitControl 'Продолжить Перигей'
    Set-OrbitMarker 'restrict'
    $null = Find-OrbitControl 'Перигей · запуск отключён на ПК' 'false'
    Set-OrbitMarker 'allow'
    $null = Find-OrbitControl 'Продолжить Перигей'
    Set-OrbitMarker 'exit-game'
    Wait-OrbitMarker 'ended'
    $null = Find-OrbitControl 'Запустить Перигей'
    if ($ImLauncher) {
        Invoke-OrbitEmulator shell settings put system user_rotation 0
        Start-Sleep -Seconds 1
        Set-OrbitMarker 'im-test'
        Wait-OrbitMarker 'im-published'
        $null = Find-OrbitControl 'Войти на сервер Плато'
        $null = Find-OrbitControl 'Запустить сервер Плато'
        Save-OrbitRemote 'im-phone'
        Tap-OrbitControl (Find-OrbitControl 'Запустить сборку Плато')
        Wait-OrbitMarker 'launch-held'
        $other = Find-OrbitControl 'Перигей · ожидаем ответ ПК' 'false' 5
        Tap-OrbitControl $other
        Set-OrbitMarker 'tap-disabled'
        Wait-OrbitMarker 'launch-denied'
        $null = Find-OrbitControl 'Перигей · запуск отключён на ПК' 'false'
        Set-OrbitMarker 'grant-again'
        Write-Output 'Other tiles stayed disabled, metrics arrived during launch and revocation cancelled the request.'
        Tap-OrbitControl (Find-OrbitControl 'Запустить сборку Плато')
        Wait-OrbitMarker 'slow-game'
        $null = Find-OrbitControl 'Запускается Плато' 'false'
        $null = Find-OrbitControl 'Войти на сервер Плато'
        Set-OrbitMarker 'observe-done'
        Wait-OrbitMarker 'launch-checked'
        Invoke-OrbitEmulator shell settings put system user_rotation 1
        Start-Sleep -Seconds 1
        Save-OrbitRemote 'im-pad'
        Tap-OrbitControl (Find-OrbitControl 'Войти на сервер Плато')
        Wait-OrbitMarker 'join-checked'
        Tap-OrbitControl (Find-OrbitControl 'Запустить сервер Плато')
        Wait-OrbitMarker 'host-checked'
        Wait-OrbitMarker 'im-removed'
        Invoke-OrbitEmulator shell settings put system user_rotation 0
        Start-Sleep -Seconds 1
        Tap-OrbitControl (Find-OrbitControl 'Войти на сервер Плато')
        $null = Find-OrbitControl 'Действие недоступно. Проверьте сборку или сервер в ImLauncher на ПК.'
        Write-Output 'ImLauncher pack, join, host, rotation and removed target passed.'
        if ($Screenshots) { Write-Output "Orbit panel screenshots: $work" }
    }
    Set-OrbitMarker 'revoke'
    Wait-OrbitMarker 'passed'
    $null = Find-OrbitControl 'Забыть этот ПК'
    Write-Output 'Offline state, automatic reconnect, permissions, exit and revocation passed.'
    if ($CheckForget) {
        Tap-OrbitControl (Find-OrbitControl 'Забыть этот ПК')
        Tap-OrbitControl (Find-OrbitControl 'Забыть')
        $null = Find-OrbitControl 'Код Orbit'
        # Restart with the same private data. A stale network worker must not restore this PC.
        Invoke-OrbitEmulator shell am force-stop dev.orbit.launcher.mobile.preview
        Invoke-OrbitEmulator shell am start -n dev.orbit.launcher.mobile.preview/.MainActivity | Out-Null
        $null = Find-OrbitControl 'Код Orbit'
        Start-Sleep -Seconds 2
        $current = Read-OrbitScreen
        if ($current.text -notcontains 'Код Orbit' -or $current.text -contains 'Доступ отозван') {
            throw 'The preview restored its forgotten PC after restart.'
        }
        Write-Output 'The assistant forgot the revoked PC and stayed unpaired across process restart.'
    }
}
finally {
    if (($ChatOutbox -or $PanelSizing -or $ImLauncher) -and $work -and !(Test-Path -LiteralPath (Join-Path $work 'passed'))) { Set-OrbitMarker 'cancel' }
    Invoke-OrbitEmulator shell settings put system user_rotation 0
    Invoke-OrbitEmulator shell rm -f $remote
}
