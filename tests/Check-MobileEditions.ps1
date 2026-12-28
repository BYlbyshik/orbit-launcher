# Checks the packaged APKs, including Android permissions and provider names.
# Does not launch an emulator, install anything, or read an Android profile.
[CmdletBinding()]
param(
    [string] $Folder = (Join-Path $PSScriptRoot '../dist'),
    [string] $Sdk = $env:ANDROID_SDK_ROOT,
    [string] $Version = '3.0.14-Preview.2',
    [string] $PreviousPreview
)
$ErrorActionPreference = 'Stop'
if (!$Sdk) { $Sdk = Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
$tools = Get-ChildItem (Join-Path $Sdk 'build-tools') -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' } |
    Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
$aapt = Join-Path $tools.FullName 'aapt2.exe'
$signer = Join-Path $tools.FullName 'apksigner.bat'

function Get-OrbitApkSigner([string] $File) {
    $result = & $signer verify --print-certs $File
    if ($LASTEXITCODE -or ($result -join " ") -notmatch 'certificate SHA-256 digest: ([a-fA-F0-9]{64})') {
        throw "Cannot verify APK signature for $File"
    }
    return $Matches[1]
}

$previous = if ($PreviousPreview) { Get-OrbitApkSigner (Resolve-Path -LiteralPath $PreviousPreview).Path }
$products = @(
    @{ file = 'Mobile'; label = 'Orbit Complete'; id = ''; chat = $true; pcVoice = $true },
    @{ file = 'Assistant'; label = 'Orbit Mobile'; id = '.assistant'; chat = $false; pcVoice = $false },
    @{ file = 'Messenger'; label = 'Orbit Messenger'; id = '.messenger'; chat = $true; pcVoice = $false }
)

# aapt2 cannot open absolute paths with some Windows non-ASCII folder names.
Push-Location -LiteralPath $Folder
try {
    foreach ($product in $products) {
        $file = "Orbit-$($product.file)-$Version.apk"
        $package = "dev.orbit.launcher.mobile$($product.id).preview"
        $identity = Get-OrbitApkSigner $file
        if ($product.file -eq 'Mobile' -and $previous -and $identity -ne $previous) {
            throw 'Orbit Complete no longer uses the previous Preview signer.'
        }
        $info = (& $aapt dump badging $file) -join "`n"
        if ($LASTEXITCODE -or !$info.Contains("name='$package'") -or
                !$info.Contains("versionName='$($Version.ToLowerInvariant())'") -or
                !$info.Contains("application-label:'$($product.label)'")) {
            throw "Unexpected install identity in $file"
        }
        $manifest = (& $aapt dump xmltree $file --file AndroidManifest.xml) -join "`n"
        if ($LASTEXITCODE -or !$manifest.Contains("$package.updates") -or !$manifest.Contains('.PairScannerActivity')) {
            throw "Missing APK provider or scanner in $file"
        }
        foreach ($feature in 'android.permission.RECORD_AUDIO','android.permission.BIND_VPN_SERVICE',
                'android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION','.TransportActivity','.NetworkActivity',
                '.IncomingCallService','.CallAudioService',"$package.capture") {
            if ($manifest.Contains($feature) -ne $product.chat) { throw "$file has incorrect availability of $feature" }
        }
        $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $file).Path)
        try {
            foreach ($item in 'assets/lan-call.html','assets/direct-mobile.js','lib/arm64-v8a/liborbit.so','lib/x86_64/liborbit.so') {
                if (($null -ne $archive.GetEntry($item)) -ne $product.chat) { throw "$file has incorrect contents for $item" }
            }
            if (($null -ne $archive.GetEntry('assets/orbit-voice.html')) -ne $product.pcVoice) {
                throw "$file has incorrect PC voice support"
            }
        } finally { $archive.Dispose() }
        "PASS $file package, providers, permissions, native libraries and signer"
    }
} finally { Pop-Location }
