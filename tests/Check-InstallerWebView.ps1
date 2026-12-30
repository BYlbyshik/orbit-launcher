# Inspect a trusted Orbit package. Only a separate TEST_PATHS build may render previews.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Candidate,
    [string]$Bootstrapper,
    [string]$TestSetup,
    [string]$PreviewFolder = (Join-Path $PSScriptRoot '../artifacts/webview2-fix/previews')
)
$ErrorActionPreference = 'Stop'
$id = [Guid]::NewGuid().ToString('N')
$work = Join-Path ([IO.Path]::GetTempPath()) "OrbitWebView-$id"
$name = 'MicrosoftEdgeWebview2Setup.exe'
$exe = Join-Path $work $name
$package = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Candidate).ProviderPath))
$null = New-Item -ItemType Directory -Path $work
try {
    $stream = $package.GetManifestResourceStream($name)
    if (!$stream) { throw "Missing embedded $name" }
    try {
        $out = [IO.File]::Open($exe, 'CreateNew', 'Write', 'None')
        try { $stream.CopyTo($out) } finally { $out.Dispose() }
    } finally { $stream.Dispose() }
    $file = Get-Item -LiteralPath $exe
    $sig = Get-AuthenticodeSignature -LiteralPath $exe
    if ($sig.Status -ne 'Valid' -or
        $sig.SignerCertificate.GetNameInfo('SimpleName', $false) -cne 'Microsoft Corporation' -or
        $file.VersionInfo.ProductName -cne 'Microsoft Edge Update') { throw 'Unexpected WebView2 installer signature or product' }
    $hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    if ($Bootstrapper -and ($file.Length -ne (Get-Item -LiteralPath $Bootstrapper).Length -or
        $hash -ne (Get-FileHash -LiteralPath $Bootstrapper -Algorithm SHA256).Hash)) { throw 'WebView2 payload differs from the original' }
    Write-Output "PASS signed Microsoft bootstrapper, $($file.Length) bytes, SHA256 $hash"
} finally {
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
    [IO.Directory]::Delete($work)
}

if (!$TestSetup) { return }
$path = (Resolve-Path -LiteralPath $TestSetup).ProviderPath
$test = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($path))
# testRoot exists only in TEST_PATHS builds. The embedded app excludes uninstallers.
if (!$test.GetType('Setup+InstallPaths', $true).GetField('testRoot', 'NonPublic,Instance') -or
    $test.GetManifestResourceNames() -cnotcontains 'Orbit.exe') { throw 'Expected an isolated -TestBuild installer' }
$folder = (New-Item -ItemType Directory -Force -Path $PreviewFolder).FullName
$prior = @{}
foreach ($key in 'ID','SCREEN','COMPONENTS','PREVIEW_PATH','WEBVIEW') {
    $prior[$key] = [Environment]::GetEnvironmentVariable("ORBIT_SETUP_TEST_$key")
}
try {
    $env:ORBIT_SETUP_TEST_ID = $id
    $env:ORBIT_SETUP_TEST_PREVIEW_PATH = 'C:\Apps\Orbit'
    foreach ($case in 'complete-missing','messenger-missing','launcher-missing','complete-present','complete-offline') {
        $edition, $state = $case.Split('-')
        $env:ORBIT_SETUP_TEST_COMPONENTS = @{complete='all'; messenger='transport'; launcher='orbit'}[$edition]
        $env:ORBIT_SETUP_TEST_WEBVIEW = if ($state -eq 'present') { 'present' } else { 'missing' }
        $env:ORBIT_SETUP_TEST_SCREEN = if ($state -eq 'offline') { 'webview-failed' } else { 'fresh' }
        $png = Join-Path $folder "$case.png"
        $run = Start-Process -FilePath $path -WindowStyle Hidden -PassThru -ArgumentList '--preview', ('"' + $png + '"')
        if (!$run.WaitForExit(30000) -or $run.ExitCode -ne 0 -or (Get-Item -LiteralPath $png).Length -lt 100) {
            throw "Could not render $case"
        }
        Write-Output "PASS $png"
    }
} finally {
    foreach ($key in $prior.Keys) { [Environment]::SetEnvironmentVariable("ORBIT_SETUP_TEST_$key", $prior[$key]) }
}
