[CmdletBinding()]
param([string]$Drive = $env:SystemDrive, [string]$RuntimeVersion = '8.0.34')
$ErrorActionPreference='Stop'
if ($Drive -notmatch '^[a-zA-Z]:$' -or [IO.DriveInfo]::new($Drive).DriveType -ne 'Fixed') { throw 'Choose a local fixed drive.' }
$root=Split-Path $PSScriptRoot
$key='OrbitWebViewTest-'+[Guid]::NewGuid().ToString('N')
$temp=Join-Path ([IO.Path]::GetTempPath()) $key
$work=Join-Path "$Drive\" $key
if ((Test-Path -LiteralPath $work) -or (Test-Path -LiteralPath $temp)) { throw 'Temporary directory exists.' }
$src=Join-Path $temp 'src'
$prior=$env:ORBIT_WEBVIEW_PROBE
try {
    $null=New-Item -ItemType Directory -Path "$src\Installer","$src\artifacts\transport",$work
    Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $src
    foreach($item in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets','Transport','tests/WebViewProbe.cs') {
        if ($item -eq 'Transport') {
            $null=New-Item -ItemType Directory -Path "$src\Transport"
            Get-ChildItem "$root\Transport\desktop-*" -File | Copy-Item -Destination "$src\Transport"
        } else { Copy-Item -LiteralPath (Join-Path $root $item) -Destination $src -Recurse }
    }
    Copy-Item -LiteralPath "$root\Installer\LoginStartup.cs" -Destination "$src\Installer"
    Copy-Item -LiteralPath "$root\artifacts\transport\OrbitTransport.exe" -Destination "$src\artifacts\transport"
    $packages=Join-Path $root 'artifacts/packages'
    $properties=@('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true','-p:Configuration=Release',
        '-p:PublishSingleFile=true','-p:SelfContained=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true',
        '-p:StartupObject=Orbit.WebViewProbe','-p:UseSharedCompilation=false','-p:OrbitTransport=true')
    dotnet restore "$src\Orbit.csproj" @properties --packages $packages --source $packages
    if($LASTEXITCODE){throw 'Restore failed'}
    dotnet publish "$src\Orbit.csproj" @properties --no-restore -o $work -v:q
    if($LASTEXITCODE){throw 'Publish failed'}
    $entry="$work\Orbit Messenger.exe"
    & "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /define:MESSENGER /reference:System.Windows.Forms.dll "/out:$entry" "$root\Installer\EditionEntry.cs"
    if($LASTEXITCODE){throw 'Entry point build failed'}
    [IO.File]::WriteAllText("$work\Orbit.components","transport")
    foreach ($mode in 'fresh','restored','collision','missing') {
        $env:ORBIT_WEBVIEW_PROBE=$mode
        $result="$work\result.txt"
        if(Test-Path -LiteralPath $result){Remove-Item -LiteralPath $result}
        $proc=Start-Process -FilePath $entry -WorkingDirectory $work -WindowStyle Hidden -PassThru
        if(!$proc.WaitForExit(10000) -or $proc.ExitCode -ne 0){throw 'Messenger entry failed'}
        $until=[DateTime]::UtcNow.AddSeconds(55)
        while(!(Test-Path -LiteralPath $result) -and [DateTime]::UtcNow -lt $until){Start-Sleep -Milliseconds 250}
        Start-Sleep -Milliseconds 500
        $line=Get-Content -LiteralPath $result -Raw
        Write-Output $line
        if($line -notlike 'PASS *'){throw "Failed WebView check on $Drive ($mode)"}
    }
    $preview = Join-Path $root 'artifacts\messenger-previews'
    $null = New-Item -ItemType Directory -Force $preview
    Copy-Item -LiteralPath "$work\screen-settings.png" -Destination $preview
} finally {
    $env:ORBIT_WEBVIEW_PROBE=$prior
    foreach($parent in "$Drive\",[IO.Path]::GetTempPath()) {
        $path=Join-Path $parent $key
        if (!(Test-Path -LiteralPath $path)) {continue}
        $actual=(Resolve-Path -LiteralPath $path).ProviderPath
        if ($actual -ne [IO.Path]::GetFullPath($path) -or [IO.Path]::GetFileName($actual) -ne $key -or
            ((Get-Item -LiteralPath $actual).Attributes -band [IO.FileAttributes]::ReparsePoint)) {throw 'Unexpected test folder'}
        for ($i=0;$i -lt 12;$i++){
            try {Remove-Item -LiteralPath $actual -Recurse -Force; break}
            catch {if($i -eq 11){throw}; Start-Sleep -Milliseconds 500}
        }
    }
}
