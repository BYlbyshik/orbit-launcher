# Tests a user-approved update on a clean, disposable Android emulator only.
# No data is cleared. A second run needs another blank test profile.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [Parameter(Mandatory)][string]$PreviousFolder,
    [Parameter(Mandatory)][ValidateRange(1024,65535)][int]$AdbPort,
    [Parameter(Mandatory)][ValidatePattern('^127\.0\.0\.1:[0-9]{4,5}$')][string]$Serial,
    [string]$Adb = 'adb',
    [switch]$Direct
)

$ErrorActionPreference = 'Stop'
function Invoke-UpgradeDevice {
    $result = & $Adb -P $AdbPort -s $Serial @args
    if ($LASTEXITCODE) { throw 'Android test device unavailable or installation failed.' }
    return $result
}
if ((Invoke-UpgradeDevice shell getprop ro.kernel.qemu) -ne '1' -or
    (Invoke-UpgradeDevice shell getprop ro.boot.qemu.avd_name) -ne 'OrbitUpgrade35' -or
    (Invoke-UpgradeDevice shell getprop ro.build.version.sdk) -ne '35' -or
    (Invoke-UpgradeDevice shell getprop sys.boot_completed) -ne '1') {
    throw 'Only the disposable OrbitUpgrade35 AVD is supported.'
}
$root = 'dev.orbit.launcher.mobile'
if (Invoke-UpgradeDevice shell pm list packages $root) { throw 'Use an empty emulator with no Orbit profiles.' }

function Install-UpgradeStep([string]$File, [string]$Id, [int]$Code, [string]$User) {
    $apk = (Resolve-Path -LiteralPath $File).Path
    $install = Invoke-UpgradeDevice install --no-streaming -r $apk
    if ($install -notcontains 'Success') { throw "Android rejected $File" }
    $info = (Invoke-UpgradeDevice shell dumpsys package $Id) -join [Environment]::NewLine
    if ($info -notmatch "versionCode=$Code\s") { throw "Missing $Id code $Code." }
    $entry = Invoke-UpgradeDevice shell pm list packages -U $Id | Where-Object { $_.StartsWith("package:$Id uid:") }
    if (!$entry -or ($User -and $User -ne $entry)) { throw "App identity changed for $Id." }
    Write-Host "PASS $entry versionCode=$Code"
    return $entry
}

$classic = Install-UpgradeStep "$PreviousFolder/v3.0.3/Orbit-Mobile.apk" $root 30058
$null = Install-UpgradeStep "$PreviousFolder/v3.0.14/Orbit-Mobile.apk" $root 30059 $classic
$null = Install-UpgradeStep "$Folder/Orbit-Classic.apk" $root 30150 $classic

$editions = @(
    @{ name = 'Assistant'; id = '.assistant'; prefix = 'Assistant' },
    @{ name = 'Messenger'; id = '.messenger'; prefix = 'Messenger' },
    @{ name = 'Complete'; id = ''; prefix = 'Mobile' }
)
foreach ($edition in $editions) {
    $id = "$root$($edition.id).preview"
    $prefix = "Orbit-$($edition.prefix)-3.0.14-Preview"
    $user = Install-UpgradeStep "$PreviousFolder/android-3.0.14-preview.2/$prefix.2.apk" $id 30141
    if (!$Direct) { $null = Install-UpgradeStep "$Folder/$prefix.3.apk" $id 30142 $user }
    $null = Install-UpgradeStep "$Folder/Orbit-$($edition.name).apk" $id 30150 $user
}
if (@(Invoke-UpgradeDevice shell pm list packages $root).Count -ne 4) {
    throw 'All four install identities must coexist.'
}
