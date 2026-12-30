[CmdletBinding()]
param(
    [string]$RuntimeVersion = '8.0.34',
    [string]$ApplicationPayload,
    [string]$OutputPath,
    [switch]$WithTransport,
    [switch]$TestBuild
)

$ErrorActionPreference = 'Stop'

function Assert-GuiExecutable([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $reader = [IO.BinaryReader]::new($stream)
        $stream.Position = 0x3c
        $stream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Некорректный EXE: $Path" }
        $stream.Position += 20 + 68
        if ($reader.ReadUInt16() -ne 2) { throw "Ожидается Windows GUI EXE: $Path" }
    }
    finally { $stream.Dispose() }
}

function Get-OrbitWebViewBootstrapper {
    # Only the small Evergreen bootstrapper is bundled. Microsoft's installer
    # downloads the matching Runtime when a user selects it in Orbit setup.
    $name = 'MicrosoftEdgeWebview2Setup.exe'
    $folder = Join-Path $PSScriptRoot 'artifacts\webview2-fix'
    $null = New-Item -ItemType Directory -Force $folder
    $cached = Join-Path $folder $name
    $pending = $null
    try {
        $path = $cached
        if (!(Test-Path -LiteralPath $cached -PathType Leaf)) {
            $pending = Join-Path $folder ("bootstrap-" + [Guid]::NewGuid().ToString('N') + '.exe')
            $path = $pending
            Invoke-WebRequest -UseBasicParsing -Uri 'https://go.microsoft.com/fwlink/p/?LinkId=2124703' -OutFile $pending -TimeoutSec 120
        }
        $file = Get-Item -LiteralPath $path
        $sign = Get-AuthenticodeSignature -LiteralPath $file.FullName
        if ($sign.Status -ne 'Valid' -or
            $sign.SignerCertificate.GetNameInfo('SimpleName', $false) -cne 'Microsoft Corporation' -or
            $file.VersionInfo.ProductName -cne 'Microsoft Edge Update' -or
            $file.VersionInfo.OriginalFilename -ine 'MicrosoftEdgeUpdateSetup.exe') {
            throw 'Invalid signature or product on the Microsoft WebView2 bootstrapper.'
        }
        if ($pending) { Move-Item -LiteralPath $pending -Destination $cached }
        return $cached
    } finally {
        if ($pending -and (Test-Path -LiteralPath $pending)) { Remove-Item -LiteralPath $pending }
    }
}

Push-Location -LiteralPath $PSScriptRoot
try {
    $payload = Join-Path $PSScriptRoot 'artifacts\setup-payload'
    $packages = Join-Path $PSScriptRoot 'artifacts\packages'
    $dist = Join-Path $PSScriptRoot 'dist'
    New-Item -ItemType Directory -Force -Path $payload, $dist | Out-Null

    $properties = @(
        "-p:OrbitRuntimeVersion=$RuntimeVersion"
        '-p:TargetLatestRuntimePatch=true'
        '-p:PublishSingleFile=true'
        '-p:SelfContained=true'
        '-p:IncludeNativeLibrariesForSelfExtract=true'
        '-p:EnableCompressionInSingleFile=true'
        '-p:DebugType=None'
    )

    if ($WithTransport) {
        if ($ApplicationPayload) { throw 'Use -WithTransport when building the application, not with a supplied payload.' }
        $hostPath = Join-Path $PSScriptRoot 'artifacts/transport/OrbitTransport.exe'
        if (!(Test-Path -LiteralPath $hostPath -PathType Leaf)) {
            throw 'Build the Windows module with Transport/Build-Core.ps1 -Desktop before packaging.'
        }
        $properties += '-p:OrbitTransport=true'
    } else {
        $properties += '-p:OrbitTransport=false'
    }
    $properties += '-p:IncludeSourceRevisionInInformationalVersion=false'
    if ($ApplicationPayload) {
        $app = (Get-Item -LiteralPath $ApplicationPayload).FullName
    } else {
        & dotnet restore Orbit.csproj -r win-x64 --packages $packages @properties
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить .NET Runtime.' }
        & dotnet publish Orbit.csproj -c Release -r win-x64 --no-restore -o $payload @properties
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать Orbit.' }
        $app = Join-Path $payload 'Orbit.exe'
    }
    Assert-GuiExecutable $app

    $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $manifest = Join-Path $PSScriptRoot 'Installer\Setup.manifest'
    $icon = Join-Path $PSScriptRoot 'Installer\OrbitSetup.ico'
    $source = Join-Path $PSScriptRoot 'Installer\Setup.cs'
    $windowSource = Join-Path $PSScriptRoot 'Installer\SetupWindow.cs'
    $startupSource = Join-Path $PSScriptRoot 'Installer\LoginStartup.cs'
    $compile = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
        '/reference:System.Windows.Forms.dll,System.Drawing.dll,Microsoft.CSharp.dll', "/win32manifest:$manifest", "/win32icon:$icon")
    # Each entry has a native Windows icon. Both use the same local engine,
    # updater and profile, so Complete does not carry a second .NET runtime.
    $artwork = Join-Path $payload 'EditionIcons.exe'
    & $csc /nologo /target:exe /optimize+ /define:BUILD_ARTWORK /reference:System.Drawing.dll "/out:$artwork" 'Installer\EditionIcons.cs'
    if ($LASTEXITCODE) { throw 'Не удалось подготовить значки Orbit.' }
    & $artwork $payload
    if ($LASTEXITCODE) { throw 'Не удалось создать значки Orbit.' }
    $entryResources = @()
    foreach ($edition in 'Launcher','Messenger') {
        $entry = Join-Path $payload "Orbit $edition.exe"
        $editionIcon = Join-Path $payload "$edition.ico"
        & $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /reference:System.Windows.Forms.dll `
            "/win32manifest:$manifest" "/win32icon:$editionIcon" "/define:$($edition.ToUpperInvariant())" "/out:$entry" 'Installer\EditionEntry.cs'
        if ($LASTEXITCODE) { throw "Не удалось создать Orbit $edition." }
        Assert-GuiExecutable $entry
        $entryResources += "/resource:$entry,Orbit $edition.exe"
    }
    $uninstaller = Join-Path $payload 'OrbitUninstall.exe'
    $setup = Join-Path $dist 'Orbit-Setup-x64.exe'
    $uninstallDefine = '/define:UNINSTALL'
    $webviewSources = @('WebViewRegistration.cs','Installer\WebViewRuntime.cs')
    $prerequisites = @()
    if (!$TestBuild) {
        $webview = Get-OrbitWebViewBootstrapper
        $prerequisites += "/resource:$webview,MicrosoftEdgeWebview2Setup.exe"
    }
    $setupDefine = @()
    if ($TestBuild) {
        $uninstaller = Join-Path $payload 'OrbitUninstall-Test.exe'
        $setup = Join-Path $payload 'Orbit-Setup-Test.exe'
        $uninstallDefine = '/define:UNINSTALL;TEST_PATHS'
        $setupDefine = @('/define:TEST_PATHS')
    }
    if (!$WithTransport -and !$ApplicationPayload) {
        $setupDefine += '/define:LOCAL_CHAT_ONLY'
    }

    if ($OutputPath) {
        $setup = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $setup) | Out-Null
    }
    if ($setup -eq $app -or $setup -eq $uninstaller) { throw 'Путь установщика совпадает с одним из его компонентов.' }

    $versionResource = Join-Path $payload 'installer-version.txt'
    [IO.File]::WriteAllText($versionResource, (Get-Item -LiteralPath $app).VersionInfo.ProductVersion, [Text.UTF8Encoding]::new($false))
    & $csc @compile $uninstallDefine "/out:$uninstaller" @webviewSources $source $windowSource $startupSource 'Installer\EditionIcons.cs'
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать деинсталлятор.' }
    & $csc @compile @setupDefine @entryResources @prerequisites "/out:$setup" "/resource:$app,Orbit.exe" "/resource:$uninstaller,OrbitUninstall.exe" "/resource:$versionResource,Orbit.Version.txt" @webviewSources $source $windowSource $startupSource 'Installer\EditionIcons.cs'
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать установщик.' }
    Assert-GuiExecutable $uninstaller
    Assert-GuiExecutable $setup
    Get-Item -LiteralPath $setup
}
finally {
    Pop-Location
}
