# Only the disposable API 34 guest used for the Android assistant integration.
if (!$PhoneRelay -or !$AllowEmulatorProjection -or !$Isolated -or !$VirtualCameras -or
    $package -ne 'dev.orbit.launcher.mobile.preview' -or
    (Invoke-OrbitEmulator shell getprop ro.boot.qemu.avd_name) -ne 'OrbitPanel28' -or
    (Invoke-OrbitEmulator shell getprop vendor.qemu.sf.fake_camera) -ne 'both') { throw 'Expected an empty virtual OrbitPanel28.' }
try {
    $card = Read-OrbitScreen | Where-Object { $_.'content-desc' -like 'Мира · * · Изменить громкость' } | Select-Object -First 1
    if (!$card) { throw 'Missing participant on the paired phone.' }
    Save-OrbitViewer 'assistant-group'
    Tap-OrbitControl $card
    $null = Find-OrbitControl 'Громкость · Мира'
    Tap-OrbitControl (Find-OrbitControl 'Готово')
    Tap-OrbitControl (Find-OrbitControl 'Включить камеру телефона')
    $null = Find-OrbitControl 'Видно только вам'
    $null = Find-OrbitControl 'Фронтальная камера'
    Tap-OrbitControl (Find-OrbitControl 'Отмена')
    Tap-OrbitControl (Find-OrbitControl 'Включить камеру телефона')
    Tap-OrbitControl (Find-OrbitControl 'Сменить камеру')
    $null = Find-OrbitControl 'Задняя камера'
    $commit = Find-OrbitControl 'Начать показ'
    Set-OrbitMarker 'relay-preview'
    Wait-OrbitMarker 'relay-private'
    Tap-OrbitControl $commit
    Wait-OrbitMarker 'relay-camera'
    Tap-OrbitControl (Find-OrbitControl 'Выключить камеру телефона')
    Tap-OrbitControl (Find-OrbitControl 'Показать экран телефона')
    Tap-OrbitControl (Find-OrbitControl 'Экран со звуком')
    Confirm-OrbitVirtualProjection
    Set-OrbitMarker 'relay-projection'
    Wait-OrbitMarker 'relay-rotate'
    Invoke-OrbitEmulator shell settings put system user_rotation 1
    Wait-OrbitMarker 'relay-hidden'
    Invoke-OrbitEmulator shell settings put system user_rotation 0
    Start-Sleep -Seconds 2
    Set-OrbitMarker 'relay-portrait'
    Wait-OrbitMarker 'relay-stopped'
    $null = Find-OrbitControl 'Отключить звук телефона'
    if (Invoke-OrbitEmulator shell dumpsys media_projection | Select-String -SimpleMatch $package) {
        throw 'Projection still active after losing call control.'
    }
    Set-OrbitMarker 'resume-status'
    Tap-OrbitControl (Find-OrbitControl 'Показать экран телефона')
    Tap-OrbitControl (Find-OrbitControl 'Экран со звуком')
    Confirm-OrbitVirtualProjection
    Set-OrbitMarker 'relay-restarted'
    Wait-OrbitMarker 'relay-revoked'
    $null = Find-OrbitControl 'Вернуть звук на ПК'
    Start-Sleep -Seconds 3
    if (Read-OrbitScreen | Where-Object { $_.'content-desc' -match 'показ экрана|камера телефона|камеру телефона|Показать экран телефона' }) {
        throw 'Relay controls still present after revocation.'
    }
    if (Invoke-OrbitEmulator shell dumpsys media_projection | Select-String -SimpleMatch $package) {
        throw 'Projection still active on Android.'
    }
    Tap-OrbitControl (Find-OrbitControl 'Вернуть звук на ПК')
    Set-OrbitMarker 'finish'
    Wait-OrbitMarker 'passed'
    Get-Content -LiteralPath (Join-Path $work 'output.txt') | Select-Object -Last 4
}
finally {
    if (!(Test-Path -LiteralPath (Join-Path $work 'passed'))) {
        Set-OrbitMarker 'cancel'
        Invoke-OrbitEmulator shell am force-stop $package
    }
}
