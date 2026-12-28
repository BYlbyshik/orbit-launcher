#requires -Version 7.4
# Two disposable Android 14 AVDs with synthetic cameras, no host media.
# See docs/orbit-mobile-preview.md for the required profiles.
[CmdletBinding()]
param(
    [string] $Adb = 'adb',
    [ValidateRange(1,65535)] [int] $AdbPort = 5037,
    [ValidateRange(5554, 65534)] [int] $FirstPort = 5690,
    [ValidateRange(5554, 65534)] [int] $SecondPort = 5692,
    [switch] $AllowVirtualWifiLoss,
    [switch] $CheckOutbox,
    [switch] $CheckListenOnly,
    [switch] $CheckContactQr,
    [switch] $CheckMedia,
    [switch] $ChatOnly
)

$ErrorActionPreference = 'Stop'
if (!$AllowVirtualWifiLoss -or $FirstPort -eq $SecondPort -or $FirstPort % 2 -or $SecondPort % 2) {
    throw 'Select two different disposable OrbitDuo AVDs and explicitly allow virtual Wi-Fi interruption.'
}
$a = $FirstPort
$b = $SecondPort
$pkg = 'dev.orbit.launcher.mobile.preview'
function Invoke-Duo([int]$port) {
    if ($port -notin $a,$b) { throw 'Unexpected device.' }
    & $Adb -P $AdbPort -s "127.0.0.1:$($port+1)" @args
    if ($LASTEXITCODE) { throw "ADB command failed on the test device $port." }
}
function Assert-OrbitDuo([int]$port) {
    if ((Invoke-Duo $port shell getprop ro.kernel.qemu) -ne '1' -or
        (Invoke-Duo $port shell getprop ro.boot.qemu.avd_name) -ne "OrbitDuo$port" -or
        (Invoke-Duo $port shell getprop ro.build.version.sdk) -ne '34' -or
        (Invoke-Duo $port shell getprop vendor.qemu.sf.fake_camera) -ne 'both' -or
        (Invoke-Duo $port shell settings get global mobile_data) -ne '0' -or
        (Invoke-Duo $port shell dumpsys connectivity | Select-String 'NetworkAgentInfo.*ni\{MOBILE.*CONNECTED') -or
        (Invoke-Duo $port shell settings get system accelerometer_rotation) -ne '0' -or
        (Invoke-Duo $port shell settings get system user_rotation) -ne '0' -or
        !(Invoke-Duo $port shell cmd wifi status | Select-String 'Wifi is enabled')) {
        throw 'Requires a disposable OrbitDuo Android 14 emulator in portrait with Wi-Fi only and two synthetic cameras.'
    }
    $permissions = Invoke-Duo $port shell "dumpsys package $pkg"
    foreach ($permission in 'RECORD_AUDIO', 'CAMERA', 'POST_NOTIFICATIONS') {
        if (!($permissions -match "android.permission.${permission}: granted=true")) {
            throw "Install the isolated APK with adb install -g before testing ($permission)."
        }
    }
}

function Get-DuoUi([int]$port) {
    $path="/sdcard/orbit-duo-$port.xml"
    $dump=Invoke-Duo $port shell uiautomator dump $path
    if($dump -notmatch 'dumped to:'){ return }
    [xml]$tree = Invoke-Duo $port shell cat $path
    $tree.SelectNodes('//node') | Where-Object { $_.package -eq $pkg }
}
function Find-DuoUi([int]$port,[string]$title,[int]$seconds=19) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        $node=Get-DuoUi $port |Where-Object {($_.text -eq $title -or $_.'content-desc' -eq $title)-and $_.enabled -eq 'true'}|Select-Object -First 1
        if ($node){return $node}
        Start-Sleep -Milliseconds 250
    }while($watch.Elapsed.TotalSeconds -lt $seconds)
    throw "No $title on $port"
}
function Tap-DuoNode([int]$port,$node) {
    if($node.package -ne $pkg -or $node.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$'){throw 'Unexpected application or bounds'}
    $x=[int](([int]$Matches[1] + [int]$Matches[3]) / 2)
    $y=[int](([int]$Matches[2] + [int]$Matches[4]) / 2)
    Invoke-Duo $port shell input tap $x $y
}
function Select-DuoUi([int]$port,[string]$title) {
    Tap-DuoNode $port (Find-DuoUi $port $title)
}

function Get-DuoFingerprint([string]$id) {
    if ($id -notmatch '^[0-9a-f]{64}$') { throw 'Unexpected peer ID.' }
    'Отпечаток · ' + ((0,4,8,12 | ForEach-Object { $id.Substring($_,4).ToUpperInvariant() }) -join ' ')
}

function Copy-DuoTestQr([int]$port,[string]$fingerprint) {
    $other = if ($port -eq $a) { $b } else { $a }
    $null = Find-DuoUi $port 'Мой QR-код контакта'
    $null = Find-DuoUi $port $fingerprint
    $path = [IO.Path]::GetTempFileName()
    try {
        if (!(Invoke-Duo $port shell dumpsys window | Select-String 'mCurrentFocus=' | Select-String ([regex]::Escape($pkg)))) {
            throw 'Orbit Preview must have focus.'
        }
        & $Adb -P $AdbPort -s "127.0.0.1:$($port+1)" exec-out screencap -p > $path
        if ($LASTEXITCODE) { throw 'QR capture failed.' }
        $folder = '/sdcard/Android/data/dev.orbit.test.chatpicker/files'
        Invoke-Duo $other shell "mkdir -p $folder" | Out-Null
        Invoke-Duo $other push $path "$folder/qr.png" | Out-Null
    } finally { Remove-Item -LiteralPath $path -Force }
}

function Set-DuoName([int]$port,[string]$name) {
    if($name -notin 'Aster','Polaris'){throw 'Invalid fixture name'}
    Select-DuoUi $port 'Orbit Mobile'
    Invoke-Duo $port shell "input keyevent KEYCODE_MOVE_END; input keyevent 67 67 67 67 67 67 67 67 67 67 67 67; input text $name"
    if(Invoke-Duo $port shell dumpsys input_method |Select-String 'mInputShown=true'){Invoke-Duo $port shell input keyevent 4}
    Select-DuoUi $port 'Сохранить'
    Select-DuoUi $port 'Готово'
    Select-DuoUi $port 'Мой код'
    $code=(Get-DuoUi $port|Where-Object {$_.text -match '^orbit-chat1:[a-zA-Z0-9+/]+=*$'}|Select-Object -First 1).text
    if (!$code) {throw 'No contact code'}
    $details=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($code.Substring(12)))|ConvertFrom-Json
    if($details.Name -ne $name){throw 'Wrong profile name'}
    if ($CheckContactQr) { Copy-DuoTestQr $port (Get-DuoFingerprint $details.Id) }
    Select-DuoUi $port 'Закрыть'
    return $code
}

function Add-DuoContact([int]$port,[string]$code,[string]$peer) {
    if($code -notmatch '^orbit-chat1:[a-zA-Z0-9+/]+=*$'){throw 'Not a valid test contact'}
    Select-DuoUi $port 'Добавить'
    if ($CheckContactQr) {
        Select-DuoUi $port 'Сканировать QR'
        Select-DuoUi $port 'Выбрать изображение'
        $details=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($code.Substring(12)))|ConvertFrom-Json
        $null = Find-DuoUi $port $peer
        $null = Find-DuoUi $port (Get-DuoFingerprint $details.Id)
    } else {
        Select-DuoUi $port 'Код контакта Orbit'
        Invoke-Duo $port shell input text $code
        if (Invoke-Duo $port shell dumpsys input_method | Select-String 'mInputShown=true') {Invoke-Duo $port shell input keyevent 4}
    }
    Select-DuoUi $port 'Добавить'
    $null=Find-DuoUi $port $peer
}

function Send-DuoText([int]$port,[string]$text) {
    if ($text -notmatch '^[a-zA-Z0-9]{2,24}$'){throw 'Not a fixture message'}
    Select-DuoUi $port 'Сообщение'
    Invoke-Duo $port shell input text $text
    if(Invoke-Duo $port shell dumpsys input_method |Select-String 'mInputShown=true'){Invoke-Duo $port shell input keyevent 4}
    Select-DuoUi $port 'Отправить сообщение'
}

function Assert-DuoVideo([int]$port,[switch]$Wide) {
    $bounds = (Find-DuoUi $port 'Видео звонка').bounds
    if ($bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') { throw 'No remote video bounds.' }
    $x, $y, $x1, $y1 = [int]$Matches[1], [int]$Matches[2], [int]$Matches[3], [int]$Matches[4]
    # Sample the center of the video, away from labels, status and controls.
    $path = [IO.Path]::GetTempFileName()
    try {
        if (!(Invoke-Duo $port shell dumpsys window | Select-String 'mCurrentFocus=' | Select-String ([regex]::Escape($pkg)))) {
            throw 'Orbit Preview must have focus.'
        }
        & $Adb -P $AdbPort -s "127.0.0.1:$($port+1)" exec-out screencap -p > $path
        if ($LASTEXITCODE) { throw 'Capture failed.' }
        $screen = [Drawing.Bitmap]::new($path)
        try {
            if (($screen.Width -gt $screen.Height) -ne $Wide.IsPresent) { throw 'Wrong orientation.' }
            $bright = 0
            $colour = 0
            for ($i = 40; $i -le 60; $i++) {
                for ($j = 25; $j -le 90; $j++) {
                    $pixel = $screen.GetPixel([int]($x + ($x1-$x)*$i/100), [int]($y + ($y1-$y)*$j/100))
                    if ($pixel.G -ge 165) { $bright++ }
                    if ($pixel.G -ge 90 -and [Math]::Abs([int]$pixel.R - $pixel.G) -gt 24) { $colour++ }
                }
            }
            if ($bright -lt 70 -or $colour -lt 12) { throw 'Expected a rendered, non-blank synthetic camera frame.' }
        } finally { $screen.Dispose() }
    } finally { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue }
}

function Get-DuoElapsed($nodes) {
    $value = $nodes.text | Where-Object { $_ -match '^\d{2}:\d{2}$' } | Select-Object -First 1
    if (!$value) { throw 'Missing elapsed call time.' }
    return [int]$value.Split(':')[0]*60 + [int]$value.Split(':')[1]
}

function Test-DuoReconnect([int]$offline, [int]$peer) {
    $muted = 'На связи · микрофон собеседника выключен'
    Select-DuoUi $offline 'Выключить микрофон'
    $null = Find-DuoUi $peer $muted
    $before = Get-DuoElapsed (Get-DuoUi $offline)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        Invoke-Duo $offline shell svc wifi disable
        Start-Sleep -Milliseconds 3200
        if (!(Invoke-Duo $offline shell dumpsys connectivity | Select-String 'Active default network: none')) {
            throw 'The emulator still has a default network. Disable mobile data and other fallback networks.'
        }
        $state = Get-DuoUi $offline
        if ($state.text -notcontains 'Восстанавливаем соединение…' -or
            $state.'content-desc' -notcontains 'Завершить звонок') { throw 'Missing recovery status or hang-up action.' }
        while ($clock.ElapsedMilliseconds -lt 10000) { Start-Sleep -Milliseconds 100 }
    } finally { Invoke-Duo $offline shell svc wifi enable }
    $null = Find-DuoUi $peer $muted 48
    $null = Find-DuoUi $offline 'На связи' 22
    $state = Get-DuoUi $offline
    if ($state.text -notcontains 'Включить микрофон' -or (Get-DuoElapsed $state) -le $before) {
        throw 'Mute or elapsed time was lost during recovery.'
    }
    Select-DuoUi $offline 'Включить микрофон'
    $null = Find-DuoUi $peer 'На связи'
    Write-Output "AVD $offline reconnected. Both peers kept their mute state and exchanged a fresh unmute."
}

function New-DuoPeer([int]$port,[string]$name) {
    Select-DuoUi $port 'Локальные чаты'
    Select-DuoUi $port 'Группа и настройки чатов'
    Select-DuoUi $port 'Настройки чатов'
    $net = Find-DuoUi $port 'Локальная сеть'
    if ($net.checked -ne 'false') { throw 'Expected an empty, offline Orbit Preview profile.' }
    Tap-DuoNode $port $net
    Select-DuoUi $port 'Изменить имя профиля'
    Set-DuoName $port $name
}

function Test-DuoOutbox([int]$sender,[int]$receiver) {
    # Keep the sending phone online so it really attempts delivery while the other peer is away.
    try {
        Invoke-Duo $receiver shell svc wifi disable
        Start-Sleep -Seconds 2
        Send-DuoText $sender 'DiscardWhileAway'
        $null = Find-DuoUi $sender 'DiscardWhileAway'
        $stamp = Get-DuoUi $sender | Where-Object { $_.text -like '* · В очереди' } | Select-Object -Last 1
        if (!$stamp -or $stamp.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') { throw 'No queued outgoing message.' }
        $x = [int](([int]$Matches[1] + [int]$Matches[3]) / 2)
        $y = [int](([int]$Matches[2] + [int]$Matches[4]) / 2)
        Invoke-Duo $sender shell input swipe $x $y $x $y 850
        Select-DuoUi $sender 'Удалить у себя'
        Select-DuoUi $sender 'Удалить'
        Send-DuoText $sender 'KeepWhileAway'
        $null = Find-DuoUi $sender 'KeepWhileAway'
        if ((Get-DuoUi $sender).text -contains 'DiscardWhileAway') { throw 'Pending text survived deletion.' }
        Invoke-Duo $sender shell "am force-stop $pkg; am start -n $pkg/.MainActivity" | Out-Null
        Select-DuoUi $sender 'Polaris'
        $null = Find-DuoUi $sender 'KeepWhileAway'
    } finally { Invoke-Duo $receiver shell svc wifi enable }
    $null = Find-DuoUi $receiver 'KeepWhileAway' 50
    $seen = (Get-DuoUi $receiver).text
    if ($seen -contains 'DiscardWhileAway' -or @($seen | Where-Object { $_ -eq 'KeepWhileAway' }).Count -ne 1) {
        throw 'Cancelled or duplicate text delivered after reconnection.'
    }
    Write-Output 'Standalone outbox: deleted offline text stayed deleted, next text survived restart and arrived exactly once.'
}

foreach ($port in $a,$b) {
    Assert-OrbitDuo $port
    if (($CheckContactQr -or $CheckMedia) -and
            (Invoke-Duo $port shell pm list packages dev.orbit.test.chatpicker) -notcontains 'package:dev.orbit.test.chatpicker') {
        throw 'Install the synthetic picker from tests/Build-ChatPicker.ps1 on both test AVDs first.'
    }
}
Add-Type -AssemblyName System.Drawing
$codeA = New-DuoPeer $a Aster
$codeB = New-DuoPeer $b Polaris
Add-DuoContact $a $codeB Polaris
Add-DuoContact $b $codeA Aster
Select-DuoUi $a 'Polaris'
Select-DuoUi $b 'Aster'
if ($CheckContactQr) { Write-Output 'Both QR images decoded and confirmed with matching peer fingerprints.' }
if ($CheckMedia) {
    . (Join-Path $PSScriptRoot 'AndroidPeerMedia.ps1')
    Test-DuoMedia $a $b
}
Send-DuoText $a 'HiPolaris'
$null = Find-DuoUi $b 'HiPolaris'
if ($CheckOutbox) { Test-DuoOutbox $a $b }
if ($ChatOnly) {
    Write-Output 'Standalone chat checks passed.'
    return
}
Select-DuoUi $a 'Позвонить · Polaris'
Select-DuoUi $b 'Ответить'
$null = Find-DuoUi $a 'На связи' 34
$null = Find-DuoUi $b 'На связи'
Write-Output 'First call connected.'
Select-DuoUi $a 'Завершить звонок'
$null = Find-DuoUi $b 'Звонок завершён.'

if ($CheckListenOnly) {
    # The fixture verified this isolated virtual phone has a granted synthetic
    # microphone. Make its next connection start with a denied permission.
    Assert-OrbitDuo $a
    Invoke-Duo $a shell am force-stop $pkg
    Invoke-Duo $a shell pm revoke $pkg android.permission.RECORD_AUDIO
    Invoke-Duo $a shell pm set-permission-flags $pkg android.permission.RECORD_AUDIO user-set user-fixed
}
foreach ($port in $a,$b) {
    Invoke-Duo $port shell "am force-stop $pkg; am start -n $pkg/.MainActivity" | Out-Null
}
Select-DuoUi $a 'Polaris'
Select-DuoUi $b 'Aster'
$null = Find-DuoUi $b 'HiPolaris'
Select-DuoUi $b 'Позвонить · Aster'
Select-DuoUi $a 'Ответить'
$null = Find-DuoUi $a 'На связи' 34
$expectedPeer = if ($CheckListenOnly) { 'На связи · микрофон собеседника выключен' } else { 'На связи' }
$null = Find-DuoUi $b $expectedPeer
Write-Output 'Contact, history and reverse call after app restart passed.'
if ($CheckListenOnly) {
    $null = Find-DuoUi $a 'Подключить микрофон'
    if (!(Get-DuoUi $a | Where-Object { $_.text -like '*Вы только слушаете*' })) {
        throw 'No listening-only notice after microphone denial.'
    }
    Invoke-Duo $a shell pm clear-permission-flags $pkg android.permission.RECORD_AUDIO user-set user-fixed
    Invoke-Duo $a shell pm grant $pkg android.permission.RECORD_AUDIO
    Select-DuoUi $a 'Подключить микрофон'
    $null = Find-DuoUi $a 'Включить микрофон'
    $null = Find-DuoUi $b $expectedPeer
    Select-DuoUi $a 'Включить микрофон'
    $null = Find-DuoUi $a 'Выключить микрофон'
    $null = Find-DuoUi $b 'На связи'
    Write-Output 'Microphone denied, call connected listen-only, microphone reattached muted and enabled explicitly.'
}
Select-DuoUi $a 'Включить камеру'
$null = Find-DuoUi $a 'Видно только вам'
Select-DuoUi $a 'Сменить камеру'
$null = Find-DuoUi $a 'Задняя камера'
$before = Get-DuoUi $b
if ($before.text -notcontains 'На связи' -or
    ($before.text -match 'Смотреть камеру|Скрыть видео|Камера ·') -or
    $before.'content-desc' -contains 'Видео звонка') { throw 'Preview privacy check failed.' }
Select-DuoUi $a 'Начать показ'
$null = Find-DuoUi $b 'Скрыть видео'
Assert-DuoVideo $b
Write-Output 'Private preview, camera switch and published video passed.'

foreach ($port in $a,$b) {
    if ($port -eq $a) { Test-DuoReconnect $a $b } else { Test-DuoReconnect $b $a }
    if ((Get-DuoUi $b).text -contains 'Смотреть камеру') { Select-DuoUi $b 'Смотреть камеру' }
    $null = Find-DuoUi $b 'Скрыть видео'
    Assert-DuoVideo $b
}
Select-DuoUi $b 'Развернуть'
try {
    Invoke-Duo $b shell settings put system user_rotation 1
    Start-Sleep -Seconds 2
    Assert-DuoVideo $b -Wide
} finally {
    Invoke-Duo $b shell settings put system user_rotation 0
}
Select-DuoUi $b 'Свернуть'
Select-DuoUi $b 'Скрыть видео'
$null = Find-DuoUi $b 'Смотреть камеру'
Select-DuoUi $a 'Выключить камеру'
$null = Find-DuoUi $b 'На связи'
Select-DuoUi $b 'Завершить звонок'
$null = Find-DuoUi $a 'Звонок завершён.'
Write-Output 'Standalone Android peers passed audio state, video recovery, rotation, hide and remote hang-up.'
