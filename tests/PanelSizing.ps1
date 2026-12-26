# Mounted on the isolated assistant test, with only fictional launcher entries.
if (!$PanelSizing -or !$Isolated -or $package -ne 'dev.orbit.launcher.mobile.preview') { throw 'Requires the isolated panel fixture.' }

function Test-OrbitPanelGrid([string]$name) {
    Wait-OrbitMarker $name
    $columns,$side = [int[]]((Get-Content -LiteralPath (Join-Path $work $name) -Raw).Trim().Split(' '))
    $screen = Read-OrbitScreen
    $sizes = @(foreach ($tile in $screen) {
        if ($tile.'content-desc' -match '^Запустить Луна \d+' -and
            $tile.bounds -match '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') {
            [pscustomobject]@{ X=[int]$Matches[1]; Y=[int]$Matches[2]; W=[int]$Matches[3]-[int]$Matches[1]; H=[int]$Matches[4]-[int]$Matches[2] }
        }
    })
    $top = @($sizes | Where-Object { $_.Y -eq $sizes[0].Y })
    if ($top.Count -ne $columns -or ($top | Where-Object { $_.H -ne $side -or $_.W -ne $side })) {
        throw "$name expected $columns square tiles of $side px, got $($top | ConvertTo-Json -Compress)"
    }
    $status = @($screen | Where-Object { $_.'content-desc' -eq 'Полюс · На связи' })
    if ($status.Count -ne 1 -or $status[0].bounds -notmatch '^\[(\d+),\d+\]\[(\d+),\d+\]$' -or
        ([int]$Matches[2]-[int]$Matches[1]) -lt 50) { throw 'Clipped PC connection status' }
    foreach ($action in 'Чаты','Действия с подключением','Музыка на ПК') {
        if (!($screen | Where-Object { $_.'content-desc' -eq $action -or $_.text -eq $action -or
            ($action -eq 'Музыка на ПК' -and $_.text -eq '♪  Музыка на ПК') })) { throw "Missing $action" }
    }
    Write-Output "$name matches Android: $columns columns and $side px"
    Save-OrbitViewer $name
}

$first = Find-OrbitControl 'Запустить Луна 01'
Test-OrbitPanelGrid 'preview-tall'
if ($first.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') { throw 'Missing launcher bounds' }
$x = [int](($Matches[1] -as [int]) + ([int]$Matches[3] - [int]$Matches[1])/2)
$y = [int]$Matches[2]+10
$bottom = [int]$Matches[4]
# Swipe only inside the synthetic tile grid. Make sure a repaint updates
# the last entry without jumping to the start.
for ($i=0; $i -lt 10; $i++) {
    Invoke-OrbitEmulator shell input swipe $x ($bottom + 130) $x $y 95
    Start-Sleep -Milliseconds 180
}
$null = Find-OrbitControl 'Запустить Луна 36'
Set-OrbitMarker 'scroll-down'
$null = Find-OrbitControl 'Запустить Зенит'
Invoke-OrbitEmulator shell settings put system user_rotation 1
$null = Find-OrbitControl 'Запустить Луна 01'
Set-OrbitMarker 'now-wide'
Test-OrbitPanelGrid 'preview-wide'
Invoke-OrbitEmulator shell settings put system user_rotation 0
$null = Find-OrbitControl 'Запустить Зенит'
Invoke-OrbitEmulator shell settings put system user_rotation 1
$null = Find-OrbitControl 'Запустить Луна 01'
Set-OrbitMarker 'reset-scale'
Start-Sleep -Milliseconds 1400
$null = Find-OrbitControl 'Запустить Луна 05'
Test-OrbitPanelGrid 'preview-reset'
Set-OrbitMarker 'revoke'
Wait-OrbitMarker 'passed'
$null = Find-OrbitControl 'Забыть этот ПК'
Get-Content -LiteralPath (Join-Path $work 'output.txt') | Select-Object -Last 4
