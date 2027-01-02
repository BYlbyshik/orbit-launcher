# Isolated local group hosts, no VPN adapters or real Telegram credentials.
[CmdletBinding()]
param([string]$TransportImage)
$ErrorActionPreference = 'Stop'
$root=Split-Path $PSScriptRoot
$hostImage=Join-Path $root 'artifacts/transport/OrbitTransport.exe'
if ($TransportImage) { $hostImage=(Resolve-Path -LiteralPath $TransportImage).Path }
if (!(Test-Path -LiteralPath $hostImage)) {throw 'Build local transport first.'}
$work=Join-Path ([IO.Path]::GetTempPath()) ('orbit-coordination-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
foreach ($file in 'OrbitDiagnostics.cs','NetworkCoordination.cs','NetworkCoordinationProfile.cs','NetworkLanResume.cs','NetworkBotClient.cs','NetworkBotProxy.cs','NetworkVisit.cs','NetworkText.cs'){
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $work
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CoordinationChecks.cs') -Destination $work
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LanResumeChecks.cs') -Destination $work
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CoordinationVisit.cs') -Destination $work
$window=Get-Content -Raw -LiteralPath (Join-Path $root 'GroupNetworkWindow.cs')
$end=$window.IndexOf('internal sealed partial class GroupNetworkWindow')
if ($end -le 0) {throw 'Missing mesh records'}
[IO.File]::WriteAllText((Join-Path $work 'Status.cs'), $window.Substring(0,$end))
$xml='<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework><UseWPF>true</UseWPF><DisableWinExeOutputInference>true</DisableWinExeOutputInference><Nullable>enable</Nullable><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>'
[IO.File]::WriteAllText((Join-Path $work 'Check.csproj'),$xml)
$packages=Join-Path $root 'artifacts/packages'
Push-Location -LiteralPath $work
try {
    dotnet build Check.csproj -c Release --source $packages -p:RestorePackagesPath="$packages" -v:q
    if($LASTEXITCODE){throw 'Coordination checks build failed'}
    dotnet ./bin/Release/net8.0-windows/Check.dll $hostImage
    if($LASTEXITCODE){throw 'Coordination checks failed'}
} finally {Pop-Location}
