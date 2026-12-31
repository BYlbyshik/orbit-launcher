# Checks the packaged APKs, including Android permissions and provider names.
# Does not launch an emulator, install anything, or read an Android profile.
[CmdletBinding()]
param(
    [string] $Folder = (Join-Path $PSScriptRoot '../dist'),
    [string] $Sdk = $env:ANDROID_SDK_ROOT,
    [string] $Version = '3.0.27',
    [string] $PreviousStable,
    [string] $PreviousPreview
)
$ErrorActionPreference = 'Stop'
if (!$Sdk) { $Sdk = Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
$tools = Get-ChildItem (Join-Path $Sdk 'build-tools') -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' } |
    Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
$aapt = Join-Path $tools.FullName 'aapt2.exe'
$signer = Join-Path $tools.FullName 'apksigner.bat'

function Get-OrbitApkSigner([string] $File, [switch] $Legacy) {
    $sdkFlags = if ($Legacy) { @('--max-sdk-version', '27') } else { @() }
    $result = & $signer verify --print-certs @sdkFlags $File
    if ($LASTEXITCODE -or ($result -join " ") -notmatch 'certificate SHA-256 digest: ([a-fA-F0-9]{64})') {
        throw "Cannot verify APK signature for $File"
    }
    return $Matches[1]
}

$previous = if ($PreviousPreview) { Get-OrbitApkSigner (Resolve-Path -LiteralPath $PreviousPreview).Path }
$signed = if ($PreviousStable) { Get-OrbitApkSigner (Resolve-Path -LiteralPath $PreviousStable).Path }
$preview = $Version -like '*-Preview.*'
$code = switch ($Version) { '3.0.14-Preview.3' { 30142 } '3.0.15' { 30150 } '3.0.16' { 30160 } '3.0.17' { 30170 } '3.0.18' { 30180 } '3.0.19' { 30190 } '3.0.22' { 30220 } '3.0.23' { 30230 } }
if ($Version -match '^3\.0\.(2[4-9]|[3-9][0-9])$') { $code = 30000 + 10 * [int]$Matches[1] }
$products = @(
    @{ file = 'Mobile'; label = 'Orbit Complete'; id = ''; chat = $true; pcVoice = $true },
    @{ file = 'Assistant'; label = 'Orbit Mobile'; id = '.assistant'; chat = $false; pcVoice = $false },
    @{ file = 'Messenger'; label = 'Orbit Messenger'; id = '.messenger'; chat = $true; pcVoice = $false }
)

if (!$preview) {
    $products += @{ file = 'Classic'; label = 'Orbit Classic'; chat = $true; pcVoice = $true }
}

# aapt2 cannot open absolute paths with some Windows non-ASCII folder names.
Push-Location -LiteralPath $Folder
try {
    foreach ($product in $products) {
        $file = if ($preview) { "Orbit-$($product.file)-$Version.apk" }
            elseif ($product.file -eq 'Mobile') { 'Orbit-Complete.apk' }
            else { "Orbit-$($product.file).apk" }
        $package = 'dev.orbit.launcher.mobile'
        if ($product.file -ne 'Classic') { $package += "$($product.id).preview" }
        $identity = Get-OrbitApkSigner $file
        if ($signed -and $identity -ne $signed) { throw "$file does not use the stable release signer." }
        if ($previous -and (Get-OrbitApkSigner $file -Legacy) -ne $previous) {
            throw "$file does not retain the Android 8 signer."
        }
        $info = (& $aapt dump badging $file) -join "`n"
        if ($LASTEXITCODE -or !$info.Contains("name='$package'") -or
                ($code -and !$info.Contains("versionCode='$code'")) -or
                !$info.Contains("versionName='$($Version.ToLowerInvariant())'") -or
                !$info.Contains("application-label:'$($product.label)'")) {
            throw "Unexpected install identity in $file"
        }
        $manifest = (& $aapt dump xmltree $file --file AndroidManifest.xml) -join "`n"
        if ($LASTEXITCODE -or !$manifest.Contains("$package.updates") -or !$manifest.Contains('.PairScannerActivity')) {
            throw "Missing APK provider or scanner in $file"
        }
        if ($manifest.Contains('.GroupConversationActivity')) { throw "Separate member media screen in $file" }
        foreach ($feature in 'android.permission.RECORD_AUDIO','android.permission.BIND_VPN_SERVICE',
                'android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION','.TransportActivity','.NetworkActivity',
                '.IncomingCallService','.CallAudioService',"$package.capture") {
            if ($manifest.Contains($feature) -ne $product.chat) { throw "$file has incorrect availability of $feature" }
        }
        $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $file).Path)
        try {
            $content = @('assets/lan-call.html','assets/direct-mobile.js','lib/arm64-v8a/liborbit.so','lib/x86_64/liborbit.so')
            if (!$preview -or $signed) { $content += 'lib/armeabi-v7a/liborbit.so','lib/x86/liborbit.so' }
            foreach ($item in $content) {
                if (($null -ne $archive.GetEntry($item)) -ne $product.chat) { throw "$file has incorrect contents for $item" }
            }
            if (($null -ne $archive.GetEntry('assets/orbit-voice.html')) -ne $product.pcVoice) {
                throw "$file has incorrect PC voice support"
            }
        } finally { $archive.Dispose() }
        "PASS $file package, providers, permissions, native libraries and signer"
    }
} finally { Pop-Location }
