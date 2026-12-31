[CmdletBinding()]
param([string]$RuntimeVersion = '8.0.34')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path $env:TEMP ('orbit-avatar-check-' + [guid]::NewGuid().ToString('N'))
$src = Join-Path $work 'src'
$out = Join-Path $work 'out'
New-Item -ItemType Directory -Path (Join-Path $src 'Installer') | Out-Null
Write-Output "Avatar test profile: $work"
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $src
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $src -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $src 'Installer')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ChatAvatarChecks.cs') -Destination $src
$project = Join-Path $src 'Orbit.csproj'
$packages = Join-Path $root 'artifacts/packages'
$properties = @('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:Configuration=Release','-p:SelfContained=true','-p:StartupObject=Orbit.ChatAvatarChecks',
    '-p:OutputType=Exe','-p:DisableWinExeOutputInference=true','-p:UseSharedCompilation=false')
$config = Join-Path $work 'NuGet.Config'
'<configuration><packageSources><clear/></packageSources></configuration>' | Set-Content -LiteralPath $config -Encoding utf8
dotnet restore $project @properties --packages $packages --source $packages --configfile $config
if ($LASTEXITCODE) { throw 'Local desktop packages required.' }
dotnet build $project @properties --output $out --no-restore --nologo -v:q
if ($LASTEXITCODE) { throw 'Avatar test build failed.' }
Push-Location -LiteralPath $work
try {
    foreach ($phase in 'write','reload','remove') {
        & (Join-Path $out 'Orbit.exe') $phase
        if ($LASTEXITCODE) { throw "Avatar test $phase failed." }
    }
} finally { Pop-Location }
