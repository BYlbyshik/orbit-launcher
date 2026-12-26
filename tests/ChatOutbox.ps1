# Invoked from Check-GameMobile.ps1 after verifying a disposable emulator,
# pairing the isolated APK and approving chat access. All data is fictional.
function Send-OrbitChatText([string]$Text) {
    Tap-OrbitControl (Find-OrbitControl 'Сообщение')
    Invoke-OrbitEmulator shell input text $Text
    Tap-OrbitControl (Find-OrbitControl 'Отправить сообщение')
}

function Assert-OrbitRestrictedPanel {
    # Both the loading and authenticated empty panel have a refresh button.
    # Check the server-backed placeholder and absence of Chats in one snapshot.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $screen = @(Read-OrbitScreen)
        if ($screen.text -contains 'Панель телефона' -and $screen.text -contains 'Обновить' -and
            $screen.text -contains 'Выберите приложения или показатели в настройках Orbit на ПК.') {
            if ($screen.text -contains 'Чаты' -or $screen.'content-desc' -contains 'Чаты') {
                throw 'Chats remained visible on the authenticated restricted panel.'
            }
            return
        }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt 36)
    throw 'The preview did not fetch a fresh panel with chat access disabled.'
}

function Restart-OrbitChatPreview([ValidateSet('file','text','withdraw','offline')][string]$Stage) {
    # This fixture is destructive only to the running test process. Keep its
    # private data, pairing, staged file and request IDs across launches.
    if (!$OutboxRestart -or !$ChatOutbox -or !$ChatFileProvider -or !$Isolated -or
        $package -ne 'dev.orbit.launcher.mobile.preview' -or
        $Serial -notmatch '^(emulator-|127\.0\.0\.1:)\d+$' -or
        (Invoke-OrbitEmulator shell getprop ro.kernel.qemu) -ne '1') {
        throw 'Refusing to restart anything except the isolated Orbit emulator preview.'
    }
    $beforePid = Invoke-OrbitEmulator shell pidof dev.orbit.launcher.mobile.preview
    if ($beforePid -notmatch '^\d+$') { throw 'Expected one running Orbit preview.' }
    Invoke-OrbitEmulator shell am force-stop dev.orbit.launcher.mobile.preview
    if ((Invoke-OrbitEmulator shell 'if pidof dev.orbit.launcher.mobile.preview >/dev/null; then echo running; else echo stopped; fi') -ne 'stopped') {
        throw "Orbit preview did not stop at $Stage."
    }
    Set-OrbitMarker "$Stage-stopped"
    Wait-OrbitMarker "$Stage-interrupted"
    Invoke-OrbitEmulator shell am start -n dev.orbit.launcher.mobile.preview/.MainActivity | Out-Null
    if ($Stage -eq 'withdraw') {
        Assert-OrbitRestrictedPanel
        Set-OrbitMarker 'withdraw-reopened'
        Wait-OrbitMarker 'chat-restored'
        Tap-OrbitControl (Find-OrbitControl 'Обновить')
    }
    Tap-OrbitControl (Find-OrbitControl 'Чаты')
    Tap-OrbitControl (Find-OrbitControl 'Mira')
    $null = Find-OrbitControl 'Сообщение'
    $afterPid = Invoke-OrbitEmulator shell pidof dev.orbit.launcher.mobile.preview
    if ($afterPid -notmatch '^\d+$' -or $afterPid -eq $beforePid) { throw 'The preview process did not change.' }
    if ($Stage -ne 'withdraw') { Set-OrbitMarker "$Stage-reopened" }
    Write-Output "Android preview resumed the paired chat in a new process at $Stage."
}

function Select-OrbitTestDocument {
    # Standard emulator builds use DocumentsUI. A stripped Android test
    # image may supply its own one-file ACTION_OPEN_DOCUMENT handler instead.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $opened = $false
    $downloads = $false
    do {
        if ((Invoke-OrbitEmulator shell uiautomator dump $remote) -notmatch 'dumped to:') { continue }
        [xml]$tree = Invoke-OrbitEmulator shell cat $remote
        $controls = $tree.SelectNodes('//node') | Where-Object {
            $_.package -in 'com.android.documentsui','com.google.android.documentsui'
        }
        $file = $controls | Where-Object { $_.text -eq 'OrbitTest.bin' } | Select-Object -First 1
        if ($file) { Tap-OrbitControl $file $file.package; return }
        if (!$opened) {
            $drawer = $controls | Where-Object {
                $_.class -eq 'android.widget.ImageButton' -and $_.ParentNode.'resource-id' -match ':id/toolbar$'
            } | Select-Object -First 1
            if ($drawer) { Tap-OrbitControl $drawer $drawer.package; $opened = $true }
        } elseif (!$downloads) {
            $folder = $controls | Where-Object { $_.text -in 'Downloads','Загрузки','Скачанные файлы' } |
                Select-Object -First 1
            if ($folder) { Tap-OrbitControl $folder $folder.package; $downloads = $true }
        }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt 24)
    throw 'The Android picker did not list the generated OrbitTest.bin file.'
}

function Assert-OrbitInlinePhoto {
    # A placeholder has the same accessibility label as the decoded image.
    # Inspect the actual chat card without tapping it or opening a viewer.
    Add-Type -AssemblyName System.Drawing
    $image = $remote -replace '\.xml$', '.png'
    $local = Join-Path $work 'assistant-photo.png'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        do {
            $preview = Read-OrbitScreen | Where-Object { $_.'content-desc' -eq 'Открыть фото' } | Select-Object -First 1
            if ($preview -and $preview.bounds -match '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') {
                $x, $y, $x1, $y1 = [int]$Matches[1], [int]$Matches[2], [int]$Matches[3], [int]$Matches[4]
                if (!(Invoke-OrbitEmulator shell dumpsys window | Select-String 'mCurrentFocus=' | Select-String ([regex]::Escape($package)))) {
                    throw 'Orbit Preview must have focus to sample the in-chat photo.'
                }
                Invoke-OrbitEmulator shell screencap -p $image
                Invoke-OrbitEmulator pull $image $local | Out-Null
                $frame = [Drawing.Bitmap]::new($local)
                try {
                    $middle = [int](($y+$y1)/2)
                    $left = $frame.GetPixel([int]($x+($x1-$x)*.25), $middle)
                    $right = $frame.GetPixel([int]($x+($x1-$x)*.75), $middle)
                    if ($left.G -gt 125 -and $left.B -gt 125 -and $left.R -lt 55 -and
                        $right.R -gt 200 -and $right.G -lt 130 -and $right.B -lt 115) { return }
                } finally { $frame.Dispose() }
            }
            Start-Sleep -Milliseconds 250
        } while ($clock.Elapsed.TotalSeconds -lt 30)
        throw 'Missing teal and coral halves in the assistant chat after a busy photo response.'
    } finally {
        Invoke-OrbitEmulator shell rm -f $image
        Remove-Item -LiteralPath $local -ErrorAction SilentlyContinue
    }
}

function Wait-OrbitMediaRotation([string]$Label, [int]$Rotation, [int]$Seconds = 24) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $node = Read-OrbitScreen | Where-Object { $_.text -eq $Label } | Select-Object -First 1
        if ($node -and $node.OwnerDocument.DocumentElement.rotation -eq "$Rotation") { return }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
    throw "Android did not retain '$Label' at display rotation $Rotation."
}

function Test-OrbitAssistantMedia {
    Wait-OrbitMarker 'photo-offer'
    Tap-OrbitControl (Find-OrbitControl 'Чаты')
    Tap-OrbitControl (Find-OrbitControl 'Mira')
    $null = Find-OrbitControl 'OrbitPhoto'
    $screen = @(Read-OrbitScreen)
    $accept = $screen | Where-Object { $_.text -eq 'Принять' -and $_.enabled -eq 'true' } | Select-Object -First 1
    if (!$accept -or $screen.text -notcontains 'Отклонить' -or $screen.'content-desc' -contains 'Открыть фото') {
        throw 'Expected an incoming photo offer with no preview before consent.'
    }
    Tap-OrbitControl $accept
    Wait-OrbitMarker 'photo-loaded'
    Assert-OrbitInlinePhoto
    Write-Output 'Assistant photo displayed inline after consent and one busy response.'

    Tap-OrbitControl (Find-OrbitControl 'Добавить вложение')
    Tap-OrbitControl (Find-OrbitControl 'Аудиофайл')
    $null = Find-OrbitControl 'OrbitTest.wav'
    $null = Find-OrbitControl 'Подпись к аудио'
    Tap-OrbitControl (Find-OrbitControl 'Отправить сообщение')
    Wait-OrbitMarker 'wav-recovered'
    $null = Find-OrbitControl 'Слушать'
    $screen = @(Read-OrbitScreen)
    if (@($screen | Where-Object { $_.text -eq 'OrbitTest.wav' }).Count -ne 1 -or
        $screen.text -contains 'Подпись к аудио') { throw 'Duplicate or uncleared audio draft after retry.' }

    Tap-OrbitControl (Find-OrbitControl 'Добавить вложение')
    Tap-OrbitControl (Find-OrbitControl 'Камера')
    $null = Find-OrbitControl 'Видно только вам'
    $null = Find-OrbitControl 'Задняя камера'
    Tap-OrbitControl (Find-OrbitControl 'Сменить камеру')
    $null = Find-OrbitControl 'Фронтальная камера'
    try {
        Invoke-OrbitEmulator shell settings put system user_rotation 1
        Wait-OrbitMediaRotation 'Фронтальная камера' 1
        Tap-OrbitControl (Find-OrbitControl 'Сделать снимок')
        Wait-OrbitMediaRotation 'Фото в черновике' 1
    } finally {
        Invoke-OrbitEmulator shell settings put system user_rotation 0
    }
    Wait-OrbitMediaRotation 'Фото в черновике' 0
    Tap-OrbitControl (Find-OrbitControl 'Убрать фото')
    $null = Find-OrbitControl 'Сообщение'
    $null = Find-OrbitControl 'Отправить сообщение' 'false'
    Set-OrbitMarker 'camera-discarded'
    Wait-OrbitMarker 'camera-private'

    # Reopen the private preview after discarding the landscape front shot.
    # Only the portrait rear shot is shared with the synthetic recipient.
    Tap-OrbitControl (Find-OrbitControl 'Добавить вложение')
    Tap-OrbitControl (Find-OrbitControl 'Камера')
    $null = Find-OrbitControl 'Видно только вам'
    Wait-OrbitMediaRotation 'Задняя камера' 0
    Tap-OrbitControl (Find-OrbitControl 'Сделать снимок' 'true' 120)
    Wait-OrbitMediaRotation 'Фото в черновике' 0 120
    $send = Find-OrbitControl 'Отправить сообщение'
    Set-OrbitMarker 'camera-send'
    Tap-OrbitControl $send
    Wait-OrbitMarker 'camera-delivered'
    $null = Find-OrbitControl 'Сообщение'
    $null = Find-OrbitControl 'Отправить сообщение' 'false'
    Set-OrbitMarker 'camera-cleared'
    Wait-OrbitMarker 'passed'
    Write-Output 'Assistant media passed. Retried one silent WAV, discarded the private front shot, delivered one nonblank portrait JPEG from the rear camera after consent.'
}

if ($AssistantMedia) {
    Test-OrbitAssistantMedia
    return
}

$testFile = '/sdcard/Download/OrbitTest.bin'
if ((Invoke-OrbitEmulator shell "if [ -e $testFile ]; then echo exists; else echo empty; fi") -ne 'empty') {
    throw 'The emulator already contains OrbitTest.bin. Use an empty disposable emulator.'
}
Invoke-OrbitEmulator push (Join-Path $work 'OrbitTest.bin') $testFile | Out-Null
try {
    if (!$ChatFileProvider) {
        Invoke-OrbitEmulator shell am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d "file://$testFile" | Out-Null
    }
    Tap-OrbitControl (Find-OrbitControl 'Чаты')
    Tap-OrbitControl (Find-OrbitControl 'Mira')
    Send-OrbitChatText 'before'
    Wait-OrbitMarker 'first-text'
    if ($SyntheticVoiceDraft) {
        Tap-OrbitControl (Find-OrbitControl 'Записать голосовое сообщение')
        Tap-OrbitControl (Find-OrbitControl 'Отменить запись')
        $null = Find-OrbitControl 'Сообщение'
        Tap-OrbitControl (Find-OrbitControl 'Записать голосовое сообщение')
        Start-Sleep -Milliseconds 850
        Tap-OrbitControl (Find-OrbitControl 'Закончить запись')
        $null = Find-OrbitControl 'Прослушать черновик'
        Tap-OrbitControl (Find-OrbitControl 'Отправить сообщение')
        Wait-OrbitMarker 'voice-received'
        Write-Output 'Synthetic voice: cancelled first recording, recorded a new draft and verified WAV bytes after consent.'
    }
    Tap-OrbitControl (Find-OrbitControl 'Добавить вложение')
    Tap-OrbitControl (Find-OrbitControl 'Файл')
    if (!$ChatFileProvider) { Select-OrbitTestDocument }
    $null = Find-OrbitControl 'Подпись к файлу'
    Tap-OrbitControl (Find-OrbitControl 'Отправить сообщение')
    Wait-OrbitMarker 'paused'
    Send-OrbitChatText 'during'
    Wait-OrbitMarker 'text-arrived'
    if ($OutboxRestart) { Restart-OrbitChatPreview 'file' }
    Wait-OrbitMarker 'delivered'
    Send-OrbitChatText 'after'
    if ($OutboxRestart) {
        Wait-OrbitMarker 'lost-reply-3'
        Restart-OrbitChatPreview 'text'
        foreach ($check in @(
            @{ Stage = 'withdraw'; Old = 'withdrawn'; Fresh = 'fresh' }
            @{ Stage = 'offline'; Old = 'offlineold'; Fresh = 'offlinenew' }
        )) {
            Wait-OrbitMarker ($check.Stage + '-ready')
            Send-OrbitChatText $check.Old
            Wait-OrbitMarker ($check.Stage + '-held')
            Restart-OrbitChatPreview $check.Stage
            Send-OrbitChatText $check.Fresh
            $null = Find-OrbitControl $check.Fresh
            Set-OrbitMarker ($check.Fresh + '-visible')
        }
    }
    Wait-OrbitMarker 'passed'
    if ($OutboxRestart) {
        Write-Output 'Revocation passed with a restricted panel and a fully offline permission change. Neither pending text retried and both fresh texts reached the peer once.'
    }
    $offset = Get-Content -LiteralPath (Join-Path $work 'delivered') -Raw
    Write-Output "Android chat passed. Delivered text during upload, resumed at $offset bytes, confirmed consent, 8 MiB exact bytes and one message after losing three receipts."
} finally {
    Invoke-OrbitEmulator shell rm -f $testFile
}
