[CmdletBinding()]
param([string]$RuntimeVersion = '8.0.34',[string]$TransportImage)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$hostImage = Join-Path $root 'artifacts/transport/OrbitTransport.exe'
if ($TransportImage) { $hostImage = (Resolve-Path -LiteralPath $TransportImage).Path }
if (!(Test-Path -LiteralPath $hostImage -PathType Leaf)) { throw 'Build the desktop transport core first.' }

# The test never enters Orbit.Program or DesktopPreview. It uses a hidden,
# non-activating WPF window, a fresh WebView2 profile and a local-only child.
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-link-check-' + [guid]::NewGuid().ToString('N'))
$code = Join-Path $work 'src'
$out = Join-Path $work 'out'
New-Item -ItemType Directory -Path (Join-Path $code 'Installer'),(Join-Path $code 'artifacts/transport') | Out-Null
Write-Output "Transport checks: $work"
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath $hostImage -Destination (Join-Path $code 'artifacts/transport')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'TransportChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NetworkBotChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NetworkSignalChecks.cs') -Destination $code
$directChecks = Join-Path $PSScriptRoot 'DirectControlsChecks.cs'
Copy-Item -LiteralPath $directChecks -Destination $code
$actions = Join-Path $code 'SystemActions.cs'
[IO.File]::WriteAllText($actions, [IO.File]::ReadAllText($actions).Replace('Environment.UserName','"Test user"'))
New-Item -ItemType Directory -Path (Join-Path $code 'Transport') | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'Transport/desktop-bridge.js') -Destination (Join-Path $code 'Transport')
Copy-Item -LiteralPath (Join-Path $root 'Transport/desktop-theme.css') -Destination (Join-Path $code 'Transport')
Copy-Item -LiteralPath (Join-Path $root 'Transport/desktop-compose.js') -Destination (Join-Path $code 'Transport')
$source = Join-Path $code 'TransportWindow.cs'
$text = [IO.File]::ReadAllText($source)
foreach ($pair in @(

    @('Navigate(active, page, environment, endpoint, room);','if (room == null) await ObservePage(page.CoreWebView2); Navigate(active, page, environment, endpoint, room);'),
    # Give the second test computer its own directory and one writer. Production
    # still has a single group profile, guarded by its original semaphore.
    @('readonly bool group;', 'readonly bool group; readonly bool guest = TransportChecks.Guest; static readonly SemaphoreSlim guestWriter = new(1,1);'),
    @('writer = group ? groupWriter : directWriter;', 'writer = group ? (guest ? guestWriter : groupWriter) : directWriter;'),
    @('group ? NetworkSlot.Folder(groupSlot)', 'group ? (guest ? Path.Combine(Catalog.Data,"group-guest") : NetworkSlot.Folder(groupSlot))'),
    @('using var process = Launch(stop.Token);','using var process = Launch(stop.Token); TransportChecks.Record(process);')
)) {
    if (!$text.Contains($pair[0])) { throw 'Transport harness needs updated observation points.' }
    $text = $text.Replace($pair[0],$pair[1])
}
[IO.File]::WriteAllText($source,$text)
$project = Join-Path $code 'Orbit.csproj'
$packages = Join-Path $root 'artifacts/packages'
$properties = @('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:Configuration=Release','-p:SelfContained=true','-p:StartupObject=Orbit.TransportChecks',
    '-p:OrbitTransport=true','-p:UseSharedCompilation=false')
dotnet restore $project @properties --packages $packages --source $packages
if ($LASTEXITCODE) { throw 'Local .NET packages for the desktop preview are required.' }
dotnet build $project @properties --output $out --no-restore --nologo -v:q
if ($LASTEXITCODE) { throw 'Transport harness build failed.' }
$proc = Start-Process -FilePath (Join-Path $out 'Orbit.exe') -ArgumentList '--transport-check' -WorkingDirectory $work -PassThru -WindowStyle Hidden
if (!$proc.WaitForExit(110000)) {
    if (!$proc.HasExited) { $proc.Kill() }
    throw "Transport checks timed out in $work"
}
$report = Join-Path $work 'report.txt'
if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
if ($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)) { throw "Transport checks failed in $work" }
