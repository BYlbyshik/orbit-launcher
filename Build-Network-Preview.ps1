[CmdletBinding()]
param(
    [string]$RuntimeVersion = '8.0.34',
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'

Push-Location -LiteralPath $PSScriptRoot
try {
    $payload = Join-Path $PSScriptRoot 'artifacts\network-preview-payload'
    $packages = Join-Path $PSScriptRoot 'artifacts\packages'
    $dist = Join-Path $PSScriptRoot 'dist'
    $properties = @(
        "-p:OrbitRuntimeVersion=$RuntimeVersion"
        '-p:Configuration=NetworkPreview'
        '-p:Optimize=true'
        '-p:TargetLatestRuntimePatch=true'
        '-p:DefineConstants=ORBIT_NETWORK_PREVIEW'
        '-p:PublishSingleFile=true'
        '-p:SelfContained=true'
        '-p:IncludeNativeLibrariesForSelfExtract=true'
        '-p:EnableCompressionInSingleFile=true'
        '-p:DebugType=None'
    )

    & dotnet restore Orbit.csproj -r win-x64 --packages $packages @properties
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить .NET Runtime для тестовой сборки.' }
    & dotnet publish Orbit.csproj -r win-x64 --no-restore -o $payload @properties
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать тестовую версию Orbit.' }

    $output = if ($OutputPath) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath) }
        else { Join-Path $dist 'Orbit-2.1-Network-Test-x64.exe' }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $output) | Out-Null
    Copy-Item -LiteralPath (Join-Path $payload 'Orbit.exe') -Destination $output
    Get-Item -LiteralPath $output
}
finally {
    Pop-Location
}
