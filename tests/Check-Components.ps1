param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-components-' + [guid]::NewGuid().ToString('N'))
$src = Join-Path $work 'src'
$out = Join-Path $work 'out'
Write-Output "Component checks: $work"
New-Item -ItemType Directory -Path "$src/Installer","$src/artifacts/transport","$src/Transport" | Out-Null
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $src
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $src -Recurse
}
foreach ($file in 'Installer/LoginStartup.cs','artifacts/transport/OrbitTransport.exe',
        'Transport/desktop-bridge.js','Transport/desktop-theme.css','Transport/desktop-compose.js') {
    Copy-Item -LiteralPath "$root/$file" -Destination "$src/$file"
}
Copy-Item -LiteralPath "$PSScriptRoot/ComponentChecks.cs" -Destination $src
$packages = Join-Path $root 'artifacts/packages'
dotnet build "$src/Orbit.csproj" -c Release -p:StartupObject=Orbit.ComponentChecks -p:OrbitTransport=true --source $packages -p:RestorePackagesPath="$packages" --output $out -v:q
if ($LASTEXITCODE) {throw 'Component harness did not build'}
foreach ($mode in 'legacy','all','orbit','transport','invalid') {
    if ($mode -ne 'legacy') { [IO.File]::WriteAllText("$out/Orbit.components", $mode) }
    $proc = Start-Process -FilePath "$out/Orbit.exe" -ArgumentList $mode -WorkingDirectory $work -PassThru -WindowStyle Hidden -RedirectStandardError "$work/$mode.log"
    if (!$proc.WaitForExit(30000)) {
        if (!$proc.HasExited) { $proc.Kill() }
        throw "Component check timed out for $mode"
    }
    $report = Join-Path $work "$mode.txt"
    if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
    if ($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)) {
        Get-Content -LiteralPath "$work/$mode.log" -First 30
        throw "Component checks failed for $mode"
    }
}
