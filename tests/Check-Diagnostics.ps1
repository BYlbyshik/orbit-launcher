[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-diagnostics-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'OrbitDiagnostics.cs'), (Join-Path $PSScriptRoot 'DiagnosticChecks.cs') -Destination $work
$project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><Nullable>enable</Nullable><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>'
[IO.File]::WriteAllText((Join-Path $work 'Check.csproj'),$project)
Push-Location -LiteralPath $work
try {
    dotnet run --project Check.csproj -c Release
    if ($LASTEXITCODE) {throw 'Diagnostic checks failed'}
} finally { Pop-Location }
