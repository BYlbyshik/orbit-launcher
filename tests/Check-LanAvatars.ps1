[CmdletBinding()]
param([string]$RuntimeVersion = '8.0.34')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path $env:TEMP ('orbit-lan-check-' + [guid]::NewGuid().ToString('N'))
$code = Join-Path $work 'src'
$out = Join-Path $work 'out'
New-Item -ItemType Directory -Path (Join-Path $code 'Installer') | Out-Null
Write-Output "LAN checks: $work"
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NetworkSignalChecks.cs') -Destination $code
@'
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

namespace Orbit;

static class TransportChecks
{
    internal static void Verify(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new InvalidOperationException("Failed at line " + line);
    }
    internal static void Step(string name) => Console.WriteLine(name);

    static async Task<int> Main()
    {
        if (!Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-lan-check-", StringComparison.Ordinal))
            return 2;
        typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, Path.Combine(Environment.CurrentDirectory,"synthetic-profile"));
        try {
            await NetworkSignalChecks.Run();
            Step("PASS");
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
'@ | Set-Content -LiteralPath (Join-Path $code 'LanChecks.cs') -Encoding utf8
$project = Join-Path $code 'Orbit.csproj'
$packages = Join-Path $root 'artifacts/packages'
$properties = @('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:Configuration=Release','-p:SelfContained=true','-p:StartupObject=Orbit.TransportChecks',
    '-p:OutputType=Exe','-p:DisableWinExeOutputInference=true','-p:UseSharedCompilation=false')
dotnet restore $project @properties --packages $packages --source $packages
if ($LASTEXITCODE) { throw 'Local desktop packages required.' }
dotnet build $project @properties --output $out --no-restore --nologo -v:q
if ($LASTEXITCODE) { throw 'LAN harness build failed.' }
Push-Location -LiteralPath $work
try {
    & (Join-Path $out 'Orbit.exe')
    if ($LASTEXITCODE) { throw 'LAN checks failed.' }
} finally { Pop-Location }
