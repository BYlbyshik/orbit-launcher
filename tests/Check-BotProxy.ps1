# No live bot or external proxy. All listeners and mock traffic stay on loopback.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-bot-proxy-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
foreach ($file in 'NetworkBotClient.cs','NetworkBotProxy.cs') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $work
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'BotProxyChecks.cs') -Destination $work
$xml = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0-windows</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
    <UseSharedCompilation>false</UseSharedCompilation>
  </PropertyGroup>
</Project>
'@
[IO.File]::WriteAllText((Join-Path $work 'Check.csproj'),$xml)
$packages = Join-Path $root 'artifacts/packages'
Push-Location -LiteralPath $work
try {
    dotnet build Check.csproj -c Release --source $packages -p:RestorePackagesPath="$packages" -v:q
    if ($LASTEXITCODE) {throw 'Bot proxy fixture build failed'}
    dotnet ./bin/Release/net8.0-windows/Check.dll
    if ($LASTEXITCODE) {throw 'Bot proxy checks failed'}
} finally {Pop-Location}
