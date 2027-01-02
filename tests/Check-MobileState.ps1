[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ClassesJar,
    [switch]$Isolated,
    [ValidateSet('Complete','Assistant','Messenger')][string]$Edition='Complete'
)

# Work only with the compiled classes. No Android runtime, storage or network is required.
$ErrorActionPreference = 'Stop'
$classes = (Resolve-Path -LiteralPath $ClassesJar).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-jvm-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$package = 'dev.orbit.launcher.mobile'
$suffix = if ($Edition -ne 'Complete') { '.' + $Edition.ToLowerInvariant() } else { '' }
$target = if ($Isolated) { "$package$suffix.preview" } else { $package }
$checks = 'LinkStoreChecks', 'ChatSendQueueChecks', 'ChatPeerIndexChecks', 'LanTransferWatchChecks', 'LanCallRecoveryChecks',
    'LanDeliveryRetryChecks', 'LanGroupJoinRetryChecks', 'MobileCallRosterChecks', 'NetworkRosterChecks', 'AvatarPolicyChecks',
    'MobileCallRouteChecks', 'MobileReleaseChecks', 'MobileGridChecks', 'MobileThemeChecks', 'MobileJournalChecks'
$files = foreach ($name in $checks) {
    $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot "$name.java"))
    $source = Join-Path $work "$name.java"
    [IO.File]::WriteAllText($source, $text.Replace($package, $target))
    $source
}
javac --release 11 -encoding UTF-8 -cp $classes -d $work @files
if ($LASTEXITCODE) { throw 'Android state checks did not compile.' }
foreach ($name in $checks) {
    java -cp ($work + [IO.Path]::PathSeparator + $classes) "$target.$name" $Edition
    if ($LASTEXITCODE) { throw "$name failed." }
}
