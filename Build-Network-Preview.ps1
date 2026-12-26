[CmdletBinding()]
param(
    [string]$RuntimeVersion = '8.0.34',
    [string]$OutputPath,
    [switch]$Mobile,
    [switch]$Game,
    [switch]$Desktop,
    [switch]$WithTransport,
    [switch]$SkipTransportBuild
)

$ErrorActionPreference = 'Stop'
if (($Mobile -and $Game) -or ($Desktop -and ($Mobile -or $Game))) { throw 'Выберите один режим тестовой сборки.' }

if (($WithTransport -or $SkipTransportBuild) -and !$Desktop) { throw 'Transport доступен только с -Desktop.' }
Push-Location -LiteralPath $PSScriptRoot
try {
    $payloadName = if ($Game) { 'game-preview-payload' } elseif ($Mobile) { 'mobile-preview-payload' } else { 'network-preview-payload' }
    $payload = Join-Path (Join-Path $PSScriptRoot 'artifacts') $payloadName
    $configuration = if ($Game) { 'GamePreview' } elseif ($Mobile) { 'MobilePreview' } else { 'NetworkPreview' }
    $entryPoint = if ($Game) { 'ORBIT_GAME_PREVIEW' } elseif ($Mobile) { 'ORBIT_MOBILE_PREVIEW' } else { 'ORBIT_NETWORK_PREVIEW' }
    $gamePreview = if ($Desktop) { 35 } else { 18 }
    $baseVersion = if ($Desktop) { '3.0.3' } else { '3.0.0' }
    $filename = if ($Game) { "Orbit-Game-Mode-Preview.$gamePreview-x64.exe" } elseif ($Mobile) { 'Orbit-Mobile-Assistant-Windows-x64.exe' } else { 'Orbit-2.1-Network-Test-x64.exe' }
    if ($Desktop) {
        $configuration = 'DesktopPreview'
        $entryPoint = 'ORBIT_DESKTOP_PREVIEW'
        $payload = Join-Path $PSScriptRoot 'artifacts\desktop-preview-payload'
        $filename = "Orbit-$baseVersion-Desktop-Preview.$gamePreview-x64.exe"
    }
    $packages = Join-Path $PSScriptRoot 'artifacts\packages'
    $dist = Join-Path $PSScriptRoot 'dist'
    $properties = @(
        "-p:OrbitRuntimeVersion=$RuntimeVersion"
        "-p:Configuration=$configuration"
        '-p:Optimize=true'
        '-p:TargetLatestRuntimePatch=true'
        "-p:DefineConstants=$entryPoint"
        '-p:PublishSingleFile=true'
        '-p:SelfContained=true'
        '-p:IncludeNativeLibrariesForSelfExtract=true'
        '-p:EnableCompressionInSingleFile=true'
        '-p:DebugType=None'
    )

    if ($Game -or $Desktop) {
        if ($Desktop) {
            if ($WithTransport -or $SkipTransportBuild) {
                if (!$SkipTransportBuild) {
                    & (Join-Path $PSScriptRoot 'Transport/Build-Core.ps1') -Desktop | Out-Host
                    if (!$?) { throw 'Не удалось собрать модуль прямой связи.' }
                }
                if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'artifacts/transport/OrbitTransport.exe') -PathType Leaf)) {
                    throw 'Сначала соберите Windows-модуль прямой связи через Transport/Build-Core.ps1 -Desktop.'
                }
                $properties += '-p:OrbitTransport=true'
            }
            $properties += '-p:StartupObject=Orbit.DesktopPreview'
            $properties += "-p:Version=$baseVersion-desktop-preview.$gamePreview"
        } else {
            $properties += "-p:Version=$baseVersion-game-preview.$gamePreview"
        }
        $properties += "-p:FileVersion=$baseVersion.$gamePreview"
        $properties += "-p:AssemblyVersion=$baseVersion.$gamePreview"
        $properties += '-p:IncludeSourceRevisionInInformationalVersion=false'
    }

    & dotnet restore Orbit.csproj -r win-x64 --packages $packages @properties
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить .NET Runtime для тестовой сборки.' }
    & dotnet publish Orbit.csproj -r win-x64 --no-restore -o $payload @properties
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать тестовую версию Orbit.' }

    $output = if ($OutputPath) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath) }
        else { Join-Path $dist $filename }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $output) | Out-Null
    Copy-Item -LiteralPath (Join-Path $payload 'Orbit.exe') -Destination $output
    Get-Item -LiteralPath $output
}
finally {
    Pop-Location
}
