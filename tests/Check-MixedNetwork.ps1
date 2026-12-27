# Windows-only. Test data, processes, certificates and listening ports are disposable.
# Only loopback addresses carry traffic. No adapter, media devices or app UI starts.
[CmdletBinding()]
param([string]$RuntimeVersion = '8.0.34')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-mixed-' + [guid]::NewGuid().ToString('N'))
$code = Join-Path $work 'src'
$out = Join-Path $work 'out'
New-Item -ItemType Directory -Path (Join-Path $code 'Installer') | Out-Null
Write-Output "Mixed network checks in $work"
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'MixedNetworkChecks.cs') -Destination $code
$project = Join-Path $code 'Orbit.csproj'
$packages = Join-Path $root 'artifacts/packages'
$properties = @('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:Configuration=Release','-p:SelfContained=true','-p:StartupObject=Orbit.MixedNetworkChecks',
    '-p:OrbitTransport=false','-p:UseSharedCompilation=false')
dotnet restore $project @properties --packages $packages --source $packages
if ($LASTEXITCODE) { throw 'Restore the local .NET packages first.' }
dotnet build $project @properties --output $out --no-restore --nologo -v:q
if ($LASTEXITCODE) { throw 'Mixed network harness failed to build.' }
$proc = Start-Process -FilePath (Join-Path $out 'Orbit.exe') -ArgumentList '--mixed-network-check' -WorkingDirectory $work -PassThru -WindowStyle Hidden
if (!$proc.WaitForExit(75000)) { throw "Mixed network test timed out in $work" }
$report = Join-Path $work 'result.txt'
if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
if ($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)) { throw "Mixed network test failed in $work" }
