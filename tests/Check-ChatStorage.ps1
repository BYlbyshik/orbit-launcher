# Windows-only. Current-user DPAPI uses disposable synthetic profiles.
[CmdletBinding()]
param([string]$RuntimeVersion = '8.0.34')
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$work=Join-Path ([IO.Path]::GetTempPath()) ('orbit-profile-'+[Guid]::NewGuid().ToString('N'))
$code=Join-Path $work 'src'
$out=Join-Path $work 'out'
New-Item -ItemType Directory -Path (Join-Path $code 'Installer') | Out-Null
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets'){
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ChatStorageChecks.cs') -Destination $code
$project=Join-Path $code 'Orbit.csproj'
$packages=Join-Path $root 'artifacts/packages'
$properties=@('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:Configuration=Release','-p:SelfContained=true','-p:StartupObject=Orbit.ChatStorageChecks',
    '-p:OutputType=Exe','-p:DisableWinExeOutputInference=true','-p:UseSharedCompilation=false')
dotnet restore $project @properties --packages $packages --source $packages
if ($LASTEXITCODE) {throw 'Expected cached Orbit dependencies.'}
dotnet build $project @properties --output $out --no-restore --nologo -v:q
if ($LASTEXITCODE) {throw 'Profile storage test build failed.'}
& (Join-Path $out 'Orbit.exe')
if ($LASTEXITCODE) {throw 'Profile storage checks failed.'}