# Included by DirectPhone.ps1 on a disposable phone. The fixture never
# interrupts the PC's network or a physical Android device.
if (!$GroupRecovery -or !$AllowVirtualNetworkLoss -or !$Isolated -or !$VirtualCameras -or
    $package -ne 'dev.orbit.launcher.mobile.preview' -or
    (Invoke-OrbitEmulator shell getprop ro.kernel.qemu) -ne '1' -or
    (Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -ne 'OrbitPanel28') { throw 'Wrong AVD.' }

Wait-OrbitMarker 'second-code'
$second = [IO.File]::ReadAllText((Join-Path $work 'second-code'))
if ($second -notmatch '^orbit-chat1:[a-zA-Z0-9+/]+=*$' -or $second -eq $code) { throw 'Expected a separate Windows contact.' }
Select-OrbitAction 'Добавить'
Select-OrbitAction 'Код контакта Orbit'
Invoke-OrbitEmulator shell input text $second
if (Invoke-OrbitEmulator shell dumpsys input_method | Select-String 'mInputShown=true') {
    Invoke-OrbitEmulator shell input keyevent 4
}
Select-OrbitAction 'Добавить'
$null = Find-OrbitControl 'Никита'
Set-OrbitMarker 'all-contacts'
Wait-OrbitMarker 'invited'
Select-OrbitAction 'Меридиан'
Select-OrbitAction 'Принять'
$null = Find-OrbitControl 'Позвонить · Меридиан'
Set-OrbitMarker 'joined-room'
Wait-OrbitMarker 'desktop-pair'
Select-OrbitAction 'Присоединиться'
$null = Find-OrbitControl 'Входим в звонок…'
Wait-OrbitMarker 'three-voices'
$null = Find-OrbitControl 'На связи · 3'
Save-OrbitViewer 'group'
$card = Read-OrbitScreen | Where-Object { $_.'content-desc' -like 'Мира · * · Изменить громкость' } | Select-Object -First 1
if (!$card) { throw 'Missing direct group participant card.' }
Tap-OrbitControl $card
$null = Find-OrbitControl 'Громкость · Мира'
Save-OrbitViewer 'volume'
Select-OrbitAction 'Без звука'
$null = Find-OrbitControl '0%'
Select-OrbitAction 'Сбросить'
$null = Find-OrbitControl '100%'
Select-OrbitAction 'Готово'
Select-OrbitAction 'Включить камеру'
$null = Find-OrbitControl 'Видно только вам'
Set-OrbitMarker 'group-preview'
Wait-OrbitMarker 'private-preview'
Select-OrbitAction 'Начать показ'
Select-OrbitAction 'Выключить микрофон'
Wait-OrbitMarker 'ready-to-disconnect'
try {
    if ((Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -ne 'OrbitPanel28') { throw 'Unexpected emulator.' }
    # Android Emulator redirects 45918 to 10.0.2.15 (virtual data), while
    # WebRTC may also use 10.0.2.16 (virtual Wi-Fi). Interrupt both routes.
    Invoke-OrbitEmulator shell svc data disable
    Invoke-OrbitEmulator shell svc wifi disable
    $timer = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds 3
    if (!(Invoke-OrbitEmulator shell dumpsys connectivity | Select-String 'Active default network: none')) {
        throw 'The Android emulator still has a route.'
    }
    Set-OrbitMarker 'wifi-off'
    $null = Find-OrbitControl 'Восстанавливаем соединение…'
    Save-OrbitViewer 'reconnecting'
    Wait-OrbitMarker 'desktop-voice'
    while ($timer.ElapsedMilliseconds -lt 10000) { Start-Sleep -Milliseconds 100 }
} finally {
    if ((Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -eq 'OrbitPanel28') {
        Invoke-OrbitEmulator shell svc data enable
        Invoke-OrbitEmulator shell svc wifi enable
    }
}
Set-OrbitMarker 'wifi-on'
# The two desktop peers may still show connected while the phone's routes change.
# Require both directions of the handshake before measuring fresh camera frames.
$null = Find-OrbitControl 'На связи · 3' 'true' 52
Set-OrbitMarker 'phone-connected'
Wait-OrbitMarker 'group-recovered'
$null = Find-OrbitControl 'На связи · 3'
$null = Find-OrbitControl 'Включить микрофон'
Save-OrbitViewer 'recovered'
Select-OrbitAction 'Выключить камеру'
Select-OrbitAction 'Включить микрофон'
Wait-OrbitMarker 'phone-voice'
Select-OrbitAction 'Выйти из звонка'
Wait-OrbitMarker 'passed'
Get-Content -LiteralPath (Join-Path $work 'output.txt')
