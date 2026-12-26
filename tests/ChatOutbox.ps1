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
