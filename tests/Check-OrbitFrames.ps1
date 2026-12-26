# Run without a phone, a peer connection or a user profile. Requires .NET 8+ and JDK 11+.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-frames-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
Write-Output "Frame checks: $work"
$java = Join-Path $root 'mobile/android/src/dev/orbit/launcher/mobile/OrbitFrames.java'
$project = Join-Path $work 'Frames.csproj'
$major = [int]((dotnet --version).Split('.')[0])
if ($major -lt 8) { throw 'Use the .NET 8 SDK or later.' }
"<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>net$major.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>" |
    Set-Content -LiteralPath $project
Copy-Item -LiteralPath (Join-Path $root 'OrbitFrames.cs'),(Join-Path $PSScriptRoot 'OrbitFramesChecks.cs') -Destination $work
dotnet build $project --source $work -p:NuGetAudit=false -v:q
if ($LASTEXITCODE) { throw 'Frame test build failed.' }
$dll = Join-Path $work "bin/Debug/net$major.0/Frames.dll"
dotnet $dll write (Join-Path $work 'windows.bin')
if ($LASTEXITCODE) { throw 'Windows write checks failed.' }
$watch = Join-Path (Split-Path -Parent $java) 'LanTransferWatch.java'
javac --release 11 -encoding UTF-8 -d $work $java $watch (Join-Path $PSScriptRoot 'OrbitFramesChecks.java') (Join-Path $PSScriptRoot 'LanTransferWatchChecks.java')
if ($LASTEXITCODE) { throw 'Java test build failed.' }
java -cp $work dev.orbit.launcher.mobile.LanTransferWatchChecks
if ($LASTEXITCODE) { throw 'Android transfer timeout checks failed.' }
java -cp $work dev.orbit.launcher.mobile.OrbitFramesChecks $work
if ($LASTEXITCODE) { throw 'Java read/write checks failed.' }
dotnet $dll read (Join-Path $work 'android.bin')
if ($LASTEXITCODE) { throw 'Windows read checks failed.' }
