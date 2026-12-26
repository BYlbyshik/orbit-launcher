param([string]$RuntimeVersion = '8.0.34')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-upload-' + [guid]::NewGuid().ToString('N'))
$code = Join-Path $work 'code'
New-Item -Path $code,(Join-Path $code 'Installer') -ItemType Directory -Force | Out-Null
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'MobileUploadChecks.cs') -Destination $code

$project = Join-Path $code 'Orbit.csproj'
$settings = @('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:SelfContained=true','-p:Configuration=Release','-p:StartupObject=Orbit.MobileUploadChecks')
$packages = Join-Path $root 'artifacts/packages'
dotnet restore $project @settings --packages $packages --source $packages
if ($LASTEXITCODE) { throw 'Build a game preview to cache its runtime and packages first.' }
dotnet build $project @settings --no-restore
if ($LASTEXITCODE) { throw 'Failed to build upload checks.' }

$exe = Join-Path $code 'bin/Release/net8.0-windows10.0.19041.0/win-x64/Orbit.exe'
$out = Join-Path $work 'output.txt'
$errors = Join-Path $work 'errors.txt'
$test = Start-Process -FilePath $exe -WorkingDirectory $work -PassThru -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $errors
if (!$test.WaitForExit(60000)) { throw "Upload checks timed out in $work" }
Get-Content -LiteralPath $out,$errors
if ($test.ExitCode) { throw "Upload checks failed in $work" }
