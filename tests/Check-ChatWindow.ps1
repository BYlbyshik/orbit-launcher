# Run the real WPF page with hidden windows, disposable profiles and loopback addresses only.
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$work=Join-Path ([IO.Path]::GetTempPath()) ('orbit-chats-'+[Guid]::NewGuid().ToString('N'))
$code=Join-Path $work 'src'
$out=Join-Path $work 'bin'
New-Item -ItemType Directory -Path (Join-Path $code 'Installer') | Out-Null
"Chat checks in $work"
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ChatWindowChecks.cs') -Destination $code
$project=Join-Path $code 'Orbit.csproj'
$packages=Join-Path $root 'artifacts/packages'
dotnet build $project -c Release -o $out -p:StartupObject=Orbit.ChatWindowChecks --source $packages -p:RestorePackagesPath="$packages" -p:OrbitTransport=false --nologo -v:q
if($LASTEXITCODE){throw 'Chat build failed'}
foreach ($mode in 'orbit','transport') {
    [IO.File]::WriteAllText((Join-Path $out 'Orbit.components'),$mode)
    $errors=Join-Path $work "$mode-errors.txt"
    $proc=Start-Process -FilePath (Join-Path $out 'Orbit.exe') -ArgumentList '--check-chat-window',$mode -WorkingDirectory $work -PassThru -WindowStyle Hidden -RedirectStandardError $errors
    if(!$proc.WaitForExit(70000)){
        if(!$proc.HasExited){$proc.Kill()}
        throw "Chat checks timed out in $work"
    }
    $report=Join-Path $work 'report.txt'
    if($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)){
        if(Test-Path -LiteralPath $errors){Get-Content -LiteralPath $errors -First 24}
        if(Test-Path -LiteralPath $report){Get-Content -LiteralPath $report}
        throw "Chat checks failed in $work"
    }
}
foreach ($screen in 'chat-start','chat-start-narrow','chat-group','chat-group-narrow','chat-list-narrow','chat-personal','chat-personal-narrow','chat-series','chat-search','chat-light') {
    if (!(Test-Path -LiteralPath "$work/$screen.png" -PathType Leaf)) { throw "Missing $screen screenshot in $work" }
}
Get-Content -LiteralPath $report
