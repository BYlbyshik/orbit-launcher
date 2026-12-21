[CmdletBinding()]
param(
    [string]$RuntimeVersion = '8.0.34',
    [switch]$TestBuild
)

$ErrorActionPreference = 'Stop'

function Assert-GuiExecutable([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $reader = [IO.BinaryReader]::new($stream)
        $stream.Position = 0x3c
        $stream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Некорректный EXE: $Path" }
        $stream.Position += 20 + 68
        if ($reader.ReadUInt16() -ne 2) { throw "Ожидается Windows GUI EXE: $Path" }
    }
    finally { $stream.Dispose() }
}

Push-Location -LiteralPath $PSScriptRoot
try {
    $payload = Join-Path $PSScriptRoot 'artifacts\setup-payload'
    $packages = Join-Path $PSScriptRoot 'artifacts\packages'
    $dist = Join-Path $PSScriptRoot 'dist'
    New-Item -ItemType Directory -Force -Path $payload, $dist | Out-Null

    $properties = @(
        "-p:OrbitRuntimeVersion=$RuntimeVersion"
        '-p:TargetLatestRuntimePatch=true'
        '-p:PublishSingleFile=true'
        '-p:SelfContained=true'
        '-p:IncludeNativeLibrariesForSelfExtract=true'
        '-p:EnableCompressionInSingleFile=true'
        '-p:DebugType=None'
    )

    & dotnet restore Orbit.csproj -r win-x64 --packages $packages @properties
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить .NET Runtime.' }
    & dotnet publish Orbit.csproj -c Release -r win-x64 --no-restore -o $payload @properties
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать Orbit.' }

    $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $manifest = Join-Path $PSScriptRoot 'Installer\Setup.manifest'
    $source = Join-Path $PSScriptRoot 'Installer\Setup.cs'
    $startupSource = Join-Path $PSScriptRoot 'Installer\LoginStartup.cs'
    $compile = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
        '/reference:System.Windows.Forms.dll,System.Drawing.dll,Microsoft.CSharp.dll', "/win32manifest:$manifest")
    $uninstaller = Join-Path $payload 'OrbitUninstall.exe'
    $app = Join-Path $payload 'Orbit.exe'
    $setup = Join-Path $dist 'Orbit-Setup-x64.exe'
    $uninstallDefine = '/define:UNINSTALL'
    $setupDefine = @()
    if ($TestBuild) {
        $uninstaller = Join-Path $payload 'OrbitUninstall-Test.exe'
        $setup = Join-Path $payload 'Orbit-Setup-Test.exe'
        $uninstallDefine = '/define:UNINSTALL;TEST_PATHS'
        $setupDefine = @('/define:TEST_PATHS')
    }

    & $csc @compile $uninstallDefine "/out:$uninstaller" $source $startupSource
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать деинсталлятор.' }
    & $csc @compile @setupDefine "/out:$setup" "/resource:$app,Orbit.exe" "/resource:$uninstaller,OrbitUninstall.exe" $source $startupSource
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать установщик.' }
    Assert-GuiExecutable $app
    Assert-GuiExecutable $uninstaller
    Assert-GuiExecutable $setup
    Get-Item -LiteralPath $setup
}
finally {
    Pop-Location
}
