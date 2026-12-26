# Invoked from Check-GameMobile.ps1 after verifying a disposable emulator,
# pairing the isolated APK and approving chat access. All data is fictional.
function Send-OrbitChatText([string]$Text) {
    Tap-OrbitControl (Find-OrbitControl 'Сообщение')
    Invoke-OrbitEmulator shell input text $Text
    Tap-OrbitControl (Find-OrbitControl 'Отправить сообщение')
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
    Wait-OrbitMarker 'delivered'
    Send-OrbitChatText 'after'
    Wait-OrbitMarker 'passed'
    $offset = Get-Content -LiteralPath (Join-Path $work 'delivered') -Raw
    Write-Output "Android chat passed. Delivered text during upload, resumed at $offset bytes, confirmed consent, 8 MiB exact bytes and one message after losing three receipts."
} finally {
    Invoke-OrbitEmulator shell rm -f $testFile
}
