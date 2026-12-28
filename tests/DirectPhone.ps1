# Invoked from Check-GameMobile.ps1. This test exchanges fresh contact codes,
# grants projection on the disposable emulator and never captures the desktop.
if (!$DirectPhone -or !$Isolated -or (!$GroupRecovery -and !$AllowEmulatorProjection) -or
    $package -ne 'dev.orbit.launcher.mobile.preview' -or
    (Invoke-OrbitEmulator shell getprop ro.kernel.qemu) -ne '1' -or
    (Invoke-OrbitEmulator shell getprop ro.build.version.sdk) -ne '34') {
    throw 'Requires a disposable English Android 14 emulator with Orbit Preview.'
}

function Get-OrbitTestListeners {
    [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object { $_.Port -eq 45918 }
}
function Invoke-OrbitGuestRedir([string]$action) {
    # adb accepts "emu" only for emulator-<console port>. A dedicated ADB server
    # may know this AVD only by its loopback transport at console port + 1.
    $target = $Serial
    if ($Serial -match '^127\.0\.0\.1:(\d+)$') {
        $port = [int]$Matches[1] - 1
        $name = Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name
        if ($port -lt 5554 -or $port -gt 65534 -or $port % 2 -or $name -ne "OrbitDuo$port") {
            throw 'Expected a disposable OrbitDuo profile on its own emulator console.'
        }
        $target = "emulator-$port"
        $actual = & $Adb -P $AdbPort -s $target emu avd name
        if ($LASTEXITCODE -or ($actual | Select-Object -First 1).Trim() -ne $name) { throw 'Emulator name mismatch.' }
    }
    if ($action -eq 'add') { & $Adb -P $AdbPort -s $target emu redir add tcp:45918:32718 }
    else { & $Adb -P $AdbPort -s $target emu redir del tcp:45918 }
    if ($LASTEXITCODE) { throw 'Emulator route command failed.' }
}

function Select-OrbitAction([string]$Label) {
    Tap-OrbitControl (Find-OrbitControl $Label)
}
if (Get-OrbitTestListeners) { throw 'TCP port 45918 is occupied.' }
if ($VirtualCameras -and (Invoke-OrbitEmulator shell getprop vendor.qemu.sf.fake_camera) -ne 'both') {
    throw 'The camera test requires two synthetic cameras. Start the emulator with -camera-front emulated -camera-back emulated.'
}
if ($GroupRecovery -and (!$AllowVirtualNetworkLoss -or !$VirtualCameras -or
    (Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -ne 'OrbitPanel28' -or
    (Invoke-OrbitEmulator shell settings get global mobile_data) -ne '1' -or
    !(Invoke-OrbitEmulator shell cmd wifi status | Select-String 'Wifi is enabled'))) {
    throw 'Group recovery needs OrbitPanel28 with both virtual networks enabled and two synthetic cameras.'
}
$redirected = $false
$work = $null
$granted = $false
try {
    Select-OrbitAction 'Локальные чаты'
    Select-OrbitAction 'Группа и настройки чатов'
    Select-OrbitAction 'Настройки чатов'
    $network = Find-OrbitControl 'Локальная сеть'
    if ($network.checked -ne 'false') { throw 'Start with an empty standalone profile.' }
    Tap-OrbitControl $network
    Select-OrbitAction 'Готово'
    Select-OrbitAction 'Мой код'
    $phone = (Read-OrbitScreen | Where-Object { $_.text -match '^orbit-chat1:[a-zA-Z0-9+/]+=*$' } | Select-Object -First 1).text
    if (!$phone) { throw 'No standalone contact code.' }
    Select-OrbitAction 'Закрыть'
    Select-OrbitAction 'Добавить'
    # The Android listener binds the virtual network interface, not adb's loopback.
    if (!((Invoke-OrbitGuestRedir 'add') -match '^OK')) { throw 'Emulator route unavailable.' }
    $redirected = $true
    $listeners = @(Get-OrbitTestListeners)
    if ($listeners.Count -ne 1 -or $listeners[0].Address.ToString() -ne '127.0.0.1') { throw 'Expected a loopback-only listener.' }
    $result = & (Join-Path $PSScriptRoot 'Check-GameConsole.ps1') -DirectPhone -IsolatedInput -GroupRecovery:$GroupRecovery
    if ($result[-1] -notmatch '^Android emulator fixture directory: (.+)$') { throw 'No direct test host.' }
    $work = $Matches[1]
    Write-Output "Direct phone: $work"
    Wait-OrbitMarker 'windows-code'
    $code = [IO.File]::ReadAllText((Join-Path $work 'windows-code'))
    if ($code -notmatch '^orbit-chat1:[a-zA-Z0-9+/]+=*$') { throw 'Unexpected desktop code.' }
    [IO.File]::WriteAllText((Join-Path $work 'phone-code'), $phone)
    if ($VirtualCameras) { Set-OrbitMarker 'camera-test' }
    Set-OrbitMarker 'phone-ready'
    Wait-OrbitMarker 'contact-added'
    Select-OrbitAction 'Код контакта Orbit'
    Invoke-OrbitEmulator shell input text $code
    if (Invoke-OrbitEmulator shell dumpsys input_method | Select-String 'mInputShown=true') {
        Invoke-OrbitEmulator shell input keyevent 4
    }
    Select-OrbitAction 'Добавить'
    if ($GroupRecovery) {
        . (Join-Path $PSScriptRoot 'GroupPhone.ps1')
        return
    }
    Select-OrbitAction 'Мира'
    Select-OrbitAction 'Позвонить · Мира'
    Wait-OrbitMarker 'pc-sharing'
    Select-OrbitAction 'Смотреть показ'
    Wait-OrbitMarker 'watching'
    Save-OrbitViewer 'direct'
    Select-OrbitAction 'Скрыть показ'
    Set-OrbitMarker 'hidden-on-phone'
    Wait-OrbitMarker 'pc-stopped'
    Select-OrbitAction 'Показать экран'
    Select-OrbitAction 'Экран со звуком'
    Confirm-OrbitVirtualProjection
    $granted = $true
    Set-OrbitMarker 'projection-granted'
    Wait-OrbitMarker 'rotate'
    Invoke-OrbitEmulator shell settings put system user_rotation 1
    Wait-OrbitMarker 'suppressed'
    Invoke-OrbitEmulator shell settings put system user_rotation 0
    Start-Sleep -Seconds 2
    Set-OrbitMarker 'portrait'
    Wait-OrbitMarker 'resumed'
    Select-OrbitAction 'Остановить показ'
    $granted = $false
    Set-OrbitMarker 'projection-stopped'
    if ($VirtualCameras) {
        Wait-OrbitMarker 'test-camera'
        Select-OrbitAction 'Включить камеру'
        $null = Find-OrbitControl 'Видно только вам'
        $null = Find-OrbitControl 'Фронтальная камера'
        $null = Find-OrbitControl 'Начать показ'
        Select-OrbitAction 'Отмена'
        Select-OrbitAction 'Включить камеру'
        Select-OrbitAction 'Сменить камеру'
        $null = Find-OrbitControl 'Задняя камера'
        $startCamera = Find-OrbitControl 'Начать показ'
        Set-OrbitMarker 'camera-ready'
        Wait-OrbitMarker 'preview-private'
        Tap-OrbitControl $startCamera
        Wait-OrbitMarker 'camera-playing'
        Invoke-OrbitEmulator shell settings put system user_rotation 1
        Start-Sleep -Seconds 2
        $null = Find-OrbitControl 'Закрыть окно звонка'
        Set-OrbitMarker 'camera-landscape'
        Wait-OrbitMarker 'camera-rotated'
        Invoke-OrbitEmulator shell settings put system user_rotation 0
        Start-Sleep -Seconds 2
        foreach ($action in @('close', 'back')) {
            $null = Find-OrbitControl 'Выключить камеру'
            if ($action -eq 'close') { Select-OrbitAction 'Закрыть окно звонка' }
            else { Invoke-OrbitEmulator shell input keyevent 4 }
            Set-OrbitMarker "camera-$action"
            Wait-OrbitMarker "camera-quiet-$action"
            Select-OrbitAction 'Позвонить · Мира'
            Select-OrbitAction 'Включить камеру'
            $null = Find-OrbitControl 'Видно только вам'
            $publish = Find-OrbitControl 'Начать показ'
            Set-OrbitMarker "preview-$action"
            Wait-OrbitMarker "still-private-$action"
            Tap-OrbitControl $publish
            Wait-OrbitMarker "camera-resumed-$action"
        }
        Select-OrbitAction 'Выключить камеру'
    }
    Wait-OrbitMarker 'end-call'
    Select-OrbitAction 'Завершить звонок'
    Wait-OrbitMarker 'passed'
    Get-Content -LiteralPath (Join-Path $work 'output.txt')
} finally {
    if ($work -and !(Test-Path -LiteralPath (Join-Path $work 'passed'))) { Set-OrbitMarker 'cancel' }
    if ($redirected) { Invoke-OrbitGuestRedir 'del' | Out-Null }
    if ($granted) { Invoke-OrbitEmulator shell am force-stop $package }
}
