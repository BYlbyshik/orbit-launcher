# Dot-sourced by Check-AndroidPeers.ps1. The disposable OrbitDuo guests must
# have host audio disabled and the synthetic Build-ChatPicker APK installed.

function Find-DuoMediaAction([int]$port, [string]$titlePattern, [string]$action, [int]$seconds = 38) {
    # Scope the action to the attachment. Another voice or WAV bubble may
    # already have a Listen button, including a locally sent message.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $title = Get-DuoUi $port | Where-Object { $_.text -match $titlePattern } | Select-Object -Last 1
        if ($title) {
            $controls = @($title.ParentNode.SelectNodes('.//node') | Where-Object { $_.package -eq $pkg })
            $button = $controls | Where-Object { $_.text -eq $action -and $_.enabled -eq 'true' } | Select-Object -First 1
            if ($button) {
                if ($action -in 'Принять','Отклонить' -and
                    ($controls.text -match '^(Слушать|Остановить|Сохранить…)$' -or
                     $controls.'content-desc' -contains 'Открыть фото')) {
                    throw "Attachment became available before consent on guest $port."
                }
                return $button
            }
        }
        Start-Sleep -Milliseconds 300
    } while ($clock.Elapsed.TotalSeconds -lt $seconds)
    throw "No '$action' on attachment $titlePattern on guest $port."
}

function Assert-DuoMediaPhoto([int]$port) {
    # Check pixels, since the inline photo view can exist before decoding.
    $capture = [IO.Path]::GetTempFileName()
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do {
            $photo = Find-DuoUi $port 'Открыть фото' 32
            if ($photo.'content-desc' -ne 'Открыть фото' -or
                $photo.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') {
                throw 'Expected a decoded inline image, not the failed-photo fallback.'
            }
            $x, $y, $x1, $y1 = [int]$Matches[1], [int]$Matches[2], [int]$Matches[3], [int]$Matches[4]
            if (!(Invoke-Duo $port shell dumpsys window | Select-String 'mCurrentFocus=' | Select-String ([regex]::Escape($pkg)))) {
                throw 'Orbit Preview must have focus.'
            }
            & $Adb -P $AdbPort -s "127.0.0.1:$($port+1)" exec-out screencap -p > $capture
            if ($LASTEXITCODE) { throw 'Synthetic photo capture failed.' }
            $frame = [Drawing.Bitmap]::new($capture)
            try {
                $middle = [int](($y+$y1)/2)
                $left = $frame.GetPixel([int]($x+($x1-$x)*.14), $middle)
                $right = $frame.GetPixel([int]($x+($x1-$x)*.86), $middle)
                if ($left.G -gt 125 -and $left.B -gt 125 -and $left.R -lt 55 -and
                    $right.R -gt 200 -and $right.G -lt 130 -and $right.B -lt 115) { return }
            } finally { $frame.Dispose() }
            Start-Sleep -Milliseconds 300
        } while ($clock.Elapsed.TotalSeconds -lt 35)
        throw 'Missing teal and coral halves of the received JPEG.'
    } finally { Remove-Item -LiteralPath $capture -ErrorAction SilentlyContinue }
}

function Test-DuoMedia([int]$a, [int]$b) {
    if (!$AllowVirtualWifiLoss -or $a -ne $FirstPort -or $b -ne $SecondPort -or $a -eq $b -or
        $pkg -ne 'dev.orbit.launcher.mobile.preview') { throw 'Use the isolated two-emulator fixture.' }
    foreach ($port in $a,$b) {
        Assert-OrbitDuo $port
        if (!(Invoke-Duo $port shell pm path dev.orbit.test.chatpicker | Select-String '^package:')) {
            throw "Install the test-only synthetic picker on guest $port."
        }
        $null = Find-DuoUi $port 'Сообщение'
    }
    foreach ($port in $a,$b) {
        Invoke-Duo $port shell rm -f /sdcard/Android/data/dev.orbit.test.chatpicker/files/qr.png
    }

    # Removing a pending offer must withdraw the consent prompt. Never tap Accept here.
    Select-DuoUi $a 'Добавить вложение'
    Select-DuoUi $a 'Галерея'
    $null = Find-DuoUi $a 'Фото в черновике'
    Select-DuoUi $a 'Отправить сообщение'
    $null = Find-DuoMediaAction $b '^Фото$' 'Принять'
    $waiting = Find-DuoUi $a 'Ждём согласия'
    if ($waiting.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') { throw 'No pending photo status.' }
    $x = [int](([int]$Matches[1] + [int]$Matches[3]) / 2)
    $y = [int](([int]$Matches[2] + [int]$Matches[4]) / 2)
    Invoke-Duo $a shell input swipe $x $y $x $y 850
    Select-DuoUi $a 'Удалить у себя'
    Select-DuoUi $a 'Удалить'
    $null = Find-DuoUi $b 'Отменено' 35
    $after = Get-DuoUi $b
    if ($after.text -contains 'Принять' -or $after.'content-desc' -contains 'Открыть фото') {
        throw 'A withdrawn offer can still be accepted or viewed.'
    }
    Write-Output 'Deleting the pending photo withdrew the remote consent prompt.'

    foreach ($decision in 'Отклонить','Принять') {
        Select-DuoUi $a 'Добавить вложение'
        Select-DuoUi $a 'Галерея'
        $null = Find-DuoUi $a 'Фото в черновике'
        Select-DuoUi $a 'Отправить сообщение'
        Tap-DuoNode $b (Find-DuoMediaAction $b '^Фото$' $decision)
        if ($decision -eq 'Отклонить') {
            $null = Find-DuoUi $b 'Отклонено'
            $null = Find-DuoUi $a 'Отклонено' 35
            if ((Get-DuoUi $b).'content-desc' -contains 'Открыть фото') { throw 'Declined photo was rendered.' }
        } else {
            Assert-DuoMediaPhoto $b
            $null = Find-DuoUi $a 'Получено' 35
        }
    }
    Write-Output 'Photo declined, second photo accepted and rendered with both test colours.'

    Select-DuoUi $b 'Записать голосовое сообщение'
    Start-Sleep -Milliseconds 1200
    Select-DuoUi $b 'Закончить запись'
    $null = Find-DuoUi $b 'Прослушать черновик'
    Select-DuoUi $b 'Отправить сообщение'
    Tap-DuoNode $a (Find-DuoMediaAction $a '^Голосовое\s+·' 'Принять')
    $null = Find-DuoMediaAction $a '^Голосовое\s+·' 'Слушать'
    $null = Find-DuoUi $b 'Получено' 35

    Select-DuoUi $a 'Добавить вложение'
    Select-DuoUi $a 'Аудиофайл'
    $null = Find-DuoUi $a 'OrbitTest.wav'
    Select-DuoUi $a 'Отправить сообщение'
    Tap-DuoNode $b (Find-DuoMediaAction $b '^OrbitTest\.wav$' 'Принять')
    $null = Find-DuoMediaAction $b '^OrbitTest\.wav$' 'Слушать'
    Write-Output 'Voice draft and silent WAV received in opposite directions and ready for manual playback.'

    Select-DuoUi $b 'Добавить вложение'
    Select-DuoUi $b 'Файл'
    $null = Find-DuoUi $b 'Подпись к файлу'
    Select-DuoUi $b 'Отправить сообщение'
    Tap-DuoNode $a (Find-DuoMediaAction $a '^OrbitTest\.bin$' 'Принять')
    $save = Find-DuoMediaAction $a '^OrbitTest\.bin$' 'Сохранить…' 80
    $status = '/sdcard/Android/data/dev.orbit.test.chatpicker/files/export-status.txt'
    $probe = "if [ -f $status ]; then stat -c %Y $status; cat $status; fi"
    $before = @(Invoke-Duo $a shell $probe)
    Tap-DuoNode $a $save
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $report = @(Invoke-Duo $a shell $probe)
        if ($report.Count -ge 2 -and (!$before.Count -or $report[0] -ne $before[0])) {
            if ($report[1] -eq 'FAILED') { throw 'Exported file was incomplete or corrupt.' }
            if ($report[1] -ceq 'OK 8388608 b04913bce07c1cb1665d33808f99711da3875a97df4baa6366d7102d03224790') {
                Write-Output 'Received and exported 8 MiB with the expected SHA-256 digest.'
                return
            }
        }
        Start-Sleep -Milliseconds 350
    } while ($clock.Elapsed.TotalSeconds -lt 38)
    throw 'No fresh export verification from the synthetic picker.'
}
