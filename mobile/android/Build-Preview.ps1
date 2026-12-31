[CmdletBinding()]
param(
    [string] $Sdk = $env:ANDROID_SDK_ROOT,
    [string] $Output = (Join-Path $PSScriptRoot '..\..\dist\Orbit-Mobile-Assistant-Preview.apk'),
    [string] $QrLibrary,
    [switch] $Release,
    [switch] $Classic,
    [switch] $Transition,
    [switch] $Isolated,
    [switch] $WithTransport,
    [ValidateSet('Complete','Assistant','Messenger')]
    [string] $Edition = 'Complete',
    [string] $TransportRoot = (Join-Path $PSScriptRoot '..\..\artifacts\transport'),
    [switch] $CheckState,
    [string] $SigningKey,
    [string] $SigningAlias = 'orbit-mobile',
    [string] $SigningLineage,
    [string] $PreviousKey
)

$ErrorActionPreference = 'Stop'
if ($WithTransport -and !($Isolated -or $Release)) { throw 'Use -Isolated or -Release with -WithTransport.' }
if ($Isolated -and $Release) { throw 'Isolated previews cannot be published as release updates.' }
if ($Classic -and (!$Release -or $Edition -ne 'Complete' -or $Transition)) { throw 'Use -Classic only for the original stable Complete package with -Release.' }
if ($Transition -and !$Release) { throw 'The Preview 3 migration requires release signing.' }
if ($Edition -ne 'Complete' -and !($Isolated -or $Release)) { throw 'Choose -Isolated or -Release for the separate editions.' }
if ($Release -and $Edition -ne 'Assistant' -and !$WithTransport) { throw 'Complete and Messenger releases require -WithTransport.' }
if ($Edition -eq 'Assistant' -and $WithTransport) { throw 'The Assistant edition does not include Transport.' }
if ($Edition -eq 'Messenger' -and !$WithTransport) { throw 'Build Messenger with -WithTransport to include networks and calls.' }
$variant = switch ($Edition) {
    'Complete'  { @{ id = ''; label = 'Orbit Complete'; apk = 'Orbit-Mobile'; icon = 'orbit_mark' } }
    'Assistant' { @{ id = '.assistant'; label = 'Orbit Mobile'; apk = 'Orbit-Assistant'; icon = 'orbit_assistant' } }
    'Messenger' { @{ id = '.messenger'; label = 'Orbit Messenger'; apk = 'Orbit-Messenger'; icon = 'orbit_messenger' } }
}
# APK identity is permanent. A historical .preview suffix does not select the update channel.
$editionPackage = $Isolated -or ($Release -and !$Classic)
$versionCode = if ($Transition -or $Isolated) { '30142' } elseif ($Release) { '30220' } else { '30037' }
$versionName = if ($Transition -or $Isolated) { '3.0.14-preview.3' } elseif ($Release) { '3.0.22' } else { '3.0-mobile-preview.37' }
if (($Isolated -or $Release) -and !$PSBoundParameters.ContainsKey('Output')) {
    $file = if ($Transition -or $Isolated) { $variant.apk + '-' + $versionName.Replace('-preview.', '-Preview.') }
        elseif ($Classic) { 'Orbit-Classic' }
        else { 'Orbit-' + $Edition }
    $Output = Join-Path $PSScriptRoot ("..\..\dist\" + $file + ".apk")
}
if ($WithTransport) {
    $transportRoot = [IO.Path]::GetFullPath($TransportRoot)
    $transportLibs = @('lib/arm64-v8a/liborbit.so', 'lib/x86_64/liborbit.so')
    # A universal signed update must also install over the older Java-only APK on 32-bit phones.
    if ($Release) { $transportLibs += 'lib/armeabi-v7a/liborbit.so', 'lib/x86/liborbit.so' }
    foreach ($lib in $transportLibs) {
        $library = Join-Path $transportRoot $lib
        if (!(Test-Path -LiteralPath $library -PathType Leaf) -or !(Get-Item -LiteralPath $library).Length) {
            throw "Build the Android Transport core before -WithTransport. Missing $lib."
        }
    }
}
if (!$Sdk) { $Sdk = $env:ANDROID_HOME }
if (!$Sdk -and $env:LOCALAPPDATA) { $Sdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
if (!$Sdk -or !(Test-Path -LiteralPath $Sdk -PathType Container)) { throw 'Set -Sdk to an Android SDK installation.' }

$androidPlatform = Get-ChildItem -LiteralPath (Join-Path $Sdk 'platforms') -Directory |
    Where-Object { $_.Name -match '^android-[0-9]+$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'android.jar')) } |
    Sort-Object { [int] ($_.Name -replace '^android-', '') } -Descending | Select-Object -First 1
$androidTools = Get-ChildItem -LiteralPath (Join-Path $Sdk 'build-tools') -Directory |
    Where-Object { $_.Name -match '^[0-9]+\.[0-9]+\.[0-9]+$' } |
    Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
if (!$androidPlatform -or !$androidTools) { throw 'The Android SDK needs a platform and Build Tools.' }
if ([int] ($androidPlatform.Name -replace '^android-', '') -lt 34) {
    throw 'Install Android SDK Platform 34 or later to build the MediaProjection service.'
}

$apk = [IO.Path]::GetFullPath($Output)
$buildPath = Join-Path ([IO.Path]::GetTempPath()) ('orbit-android-build-' + [Guid]::NewGuid().ToString('N'))
$classes = Join-Path $buildPath 'classes'
$dex = Join-Path $buildPath 'dex'
$androidJar = Join-Path $androidPlatform.FullName 'android.jar'
$jarFile = Join-Path $buildPath 'classes.jar'
$resources = Join-Path $buildPath 'resources.zip'
$voiceAssets = Join-Path $buildPath 'voice-assets'
$resourceInput = Join-Path $buildPath 'res'
$manifest = Join-Path $buildPath 'AndroidManifest.xml'
$unsigned = Join-Path $buildPath 'unsigned.apk'
$aligned = Join-Path $buildPath 'aligned.apk'
$debugKey = Join-Path $HOME '.android\debug.keystore'

function Invoke-BuildTool([string] $Program, [string[]] $ToolArgs) {
    & $Program @ToolArgs
    if ($LASTEXITCODE -ne 0) { throw "$Program exited with code $LASTEXITCODE." }
}

New-Item -ItemType Directory -Force -Path $classes, $dex, ([IO.Path]::GetDirectoryName($apk)) | Out-Null
if ($Release) {
    if (!$SigningKey -or !$env:ORBIT_APK_PASSWORD -or !(Test-Path -LiteralPath $SigningKey -PathType Leaf)) {
        throw 'Release builds require -SigningKey and ORBIT_APK_PASSWORD.'
    }
    if ($SigningLineage -and (!$PreviousKey -or !(Test-Path -LiteralPath $PreviousKey -PathType Leaf) -or
        !(Test-Path -LiteralPath $SigningLineage -PathType Leaf))) {
        throw 'A signing lineage needs both the lineage file and the previous signing key.'
    }
} elseif (!(Test-Path -LiteralPath $debugKey)) {
    New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($debugKey)) | Out-Null
    Invoke-BuildTool 'keytool' @('-genkeypair', '-keystore', $debugKey, '-storepass', 'android',
        '-alias', 'androiddebugkey', '-keypass', 'android', '-dname', 'CN=Android Debug,O=Android,C=US',
        '-keyalg', 'RSA', '-keysize', '2048', '-validity', '10000')
}

$qrDigest = '71DE5D89341B5FCF5DD89DA7F44E84D825D0E084CDF3EC77C9ABE26B0F0CEB13'
if (!$QrLibrary) {
    $QrLibrary = Join-Path $buildPath 'zxing-core-3.5.4.jar'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://repo.maven.apache.org/maven2/com/google/zxing/core/3.5.4/core-3.5.4.jar' `
        -OutFile $QrLibrary -TimeoutSec 30
}
if ((Get-FileHash -LiteralPath $QrLibrary -Algorithm SHA256).Hash -ne $qrDigest) {
    throw 'ZXing Core 3.5.4 does not match the pinned build dependency.'
}
$QrLibrary = (Resolve-Path -LiteralPath $QrLibrary).Path
$sourceRoot = Join-Path $PSScriptRoot 'src'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'AndroidManifest.xml') -Destination $manifest
if (!$WithTransport) {
    # Keep ordinary builds free of the VPN component and the loopback HTTP exception.
    $androidNs = 'http://schemas.android.com/apk/res/android'
    $appXml = [xml][IO.File]::ReadAllText($manifest)
    $appNode = $appXml.SelectSingleNode('/manifest/application')
    $appNode.RemoveAttribute('networkSecurityConfig', $androidNs)
    foreach ($node in @($appNode.SelectNodes('activity|service'))) {
        if ($node.GetAttribute('name', $androidNs) -in '.TransportActivity','.GroupConversationActivity','.TransportVpnService','.NetworkActivity','.NetworkVpnService') {
            $null = $appNode.RemoveChild($node)
        }
    }
    $appXml.Save($manifest)
}
if ($editionPackage) {
    # Keep provider authorities, app actions, class names and package ID in the same private namespace.
    # Only the disposable build tree is changed. Existing profiles keep their original private storage.
    $sourceRoot = Join-Path $buildPath 'src'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'src') -Destination $sourceRoot -Recurse
    $package = 'dev.orbit.launcher.mobile'
    $previewPackage = $package + $variant.id + '.preview'
    foreach ($source in Get-ChildItem -LiteralPath $sourceRoot -File -Filter '*.java' -Recurse) {
        $text = [IO.File]::ReadAllText($source.FullName)
        [IO.File]::WriteAllText($source.FullName, $text.Replace($package, $previewPackage))
    }
    $androidNs = 'http://schemas.android.com/apk/res/android'
    $xml = [xml][IO.File]::ReadAllText($manifest).Replace($package, $previewPackage)
    $app = $xml.SelectSingleNode('/manifest/application')
    $null = $app.SetAttribute('label', $androidNs, $variant.label)
    foreach ($attribute in 'icon', 'roundIcon') {
        $null = $app.SetAttribute($attribute, $androidNs, '@mipmap/' + $variant.icon)
    }
    if ($Edition -eq 'Assistant') {
        # Keep the pairing camera and the update provider, but never declare
        # incoming calls, screen capture, downloads of chat media or VPN here.
        foreach ($node in @($app.SelectNodes('service|provider'))) {
            if ($node.GetAttribute('name', $androidNs) -ne '.MobileUpdateProvider') {
                $null = $app.RemoveChild($node)
            }
        }
        foreach ($node in @($xml.SelectNodes('/manifest/uses-permission|/manifest/uses-feature'))) {
            if ($node.GetAttribute('name',$androidNs) -notin 'android.permission.INTERNET',
                'android.permission.ACCESS_NETWORK_STATE','android.permission.REQUEST_INSTALL_PACKAGES',
                'android.permission.CAMERA','android.hardware.camera','android.permission.CHANGE_WIFI_MULTICAST_STATE',
                'android.permission.VIBRATE') {
                $null = $node.ParentNode.RemoveChild($node)
            }
        }
    }
    $xml.Save($manifest)
}
$sources = @(Get-ChildItem -LiteralPath $sourceRoot -Filter '*.java' -File -Recurse |
    Select-Object -ExpandProperty FullName)
Invoke-BuildTool 'javac' (@('--release', '11', '-encoding', 'UTF-8', '-classpath', ($androidJar + [IO.Path]::PathSeparator + $QrLibrary), '-d', $classes) + $sources)
Invoke-BuildTool 'jar' @('cf', $jarFile, '-C', $classes, '.')
if ($CheckState) {
    & (Join-Path $PSScriptRoot '../../tests/Check-MobileState.ps1') -ClassesJar $jarFile -Isolated:$editionPackage -Edition $Edition
}
Invoke-BuildTool (Join-Path $androidTools.FullName 'd8.bat') @('--min-api', '26', '--lib', $androidJar, '--output', $dex, $jarFile, $QrLibrary)
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'res') -Destination $resourceInput -Recurse
New-Item -ItemType Directory -Path $voiceAssets -Force | Out-Null
if ($WithTransport) {
    # Share the palette, but keep the desktop conversation layout off the
    # phone. Android has native navigation and its own attachment controls.
    $theme = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../../Transport/desktop-theme.css'))
    $desktopOnly = $theme.IndexOf('/* A confirmed session lives', [StringComparison]::Ordinal)
    if ($desktopOnly -lt 1) { throw 'Check the start of the desktop-only conversation stylesheet.' }
    [IO.File]::WriteAllText((Join-Path $voiceAssets 'direct-theme.css'), $theme.Substring(0,$desktopOnly), [Text.UTF8Encoding]::new($false))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'assets/direct-photo.js'),(Join-Path $PSScriptRoot 'assets/direct-mobile.js'),(Join-Path $PSScriptRoot 'assets/direct-mobile.css') -Destination $voiceAssets
}
if ($Edition -eq 'Complete') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'assets/orbit-voice.html'),(Join-Path $PSScriptRoot 'assets/orbit-voice.js'),
        (Join-Path $PSScriptRoot 'assets/orbit-voice.css') -Destination $voiceAssets
}
if ($Edition -ne 'Assistant') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'assets/lan-call.html'),(Join-Path $PSScriptRoot 'assets/lan-call.js'),
        (Join-Path $PSScriptRoot 'assets/lan-call.css'),(Join-Path $PSScriptRoot 'assets/call-projection.js'),
        (Join-Path $PSScriptRoot '../../Assets/LocalCall/call-output.js'),
        (Join-Path $PSScriptRoot '../../Assets/LocalCall/voice-ice.js') -Destination $voiceAssets
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../../Assets/ThirdParty/ZXing-LICENSE.txt'),
    (Join-Path $PSScriptRoot '../../Assets/ThirdParty/ZXing-NOTICE.txt') -Destination $voiceAssets
Invoke-BuildTool (Join-Path $androidTools.FullName 'aapt2.exe') @('compile', '--dir', $resourceInput, '-o', $resources)
Invoke-BuildTool (Join-Path $androidTools.FullName 'aapt2.exe') @('link', '-I', $androidJar, $resources,
    '-A', $voiceAssets, '--manifest', $manifest, '--min-sdk-version', '26', '--target-sdk-version', '34',
    '--version-code', $versionCode, '--version-name', $versionName, '-o', $unsigned)
Invoke-BuildTool 'jar' @('uf', $unsigned, '-C', $dex, 'classes.dex')
if ($WithTransport) {
    $nativeArgs = @('uf', $unsigned)
    foreach ($lib in $transportLibs) { $nativeArgs += '-C', $transportRoot, $lib }
    Invoke-BuildTool 'jar' $nativeArgs
}
Invoke-BuildTool (Join-Path $androidTools.FullName 'zipalign.exe') @('-f', '4', $unsigned, $aligned)
$sign = @('sign')
if ($Release) {
    if ($SigningLineage) {
        # Keep Android 8 and prior sideloaded installs on the original certificate.
        $sign += @('--lineage', $SigningLineage, '--rotation-min-sdk-version', '28', '--ks', $PreviousKey,
            '--ks-key-alias', 'androiddebugkey', '--ks-pass', 'pass:android', '--key-pass', 'pass:android', '--next-signer')
    }
    $sign += @('--ks', $SigningKey, '--ks-key-alias', $SigningAlias,
        '--ks-pass', 'env:ORBIT_APK_PASSWORD', '--key-pass', 'env:ORBIT_APK_PASSWORD')
} else {
    $sign += @('--ks', $debugKey, '--ks-key-alias', 'androiddebugkey', '--ks-pass', 'pass:android', '--key-pass', 'pass:android')
}
Invoke-BuildTool (Join-Path $androidTools.FullName 'apksigner.bat') ($sign + @('--v4-signing-enabled', 'false', '--out', $apk, $aligned))
Invoke-BuildTool (Join-Path $androidTools.FullName 'apksigner.bat') @('verify', '--verbose', $apk)
Write-Output $apk
