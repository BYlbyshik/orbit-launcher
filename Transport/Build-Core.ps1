[CmdletBinding()]
param(
    [switch]$Desktop, [switch]$Android, [switch]$Test, [switch]$AllAndroidAbis,
    [switch]$KeepBuildDirectory,
    [string]$WintunArchive, [string]$Ndk = $env:ANDROID_NDK_ROOT, [string]$GoPath
)
$ErrorActionPreference = 'Stop'
if (-not ($Desktop -or $Android)) { throw 'Choose -Desktop and/or -Android' }
$root = Split-Path $PSScriptRoot
$output = Join-Path $root 'artifacts/transport'
if (-not $WintunArchive) { $WintunArchive = Join-Path $output 'wintun-0.14.1.zip' }
if ($Android -and !$Ndk) { throw 'Set -Ndk or ANDROID_NDK_ROOT to Android NDK r28c.' }
$workRoot = if ($KeepBuildDirectory) { Join-Path $root 'artifacts' } else { [IO.Path]::GetTempPath() }
$work = Join-Path $workRoot ("orbit-net-"+[Guid]::NewGuid().ToString("N"))
$entry = @{}
foreach ($key in 'GOOS','GOARCH','GOPATH','CGO_ENABLED','GOWORK','GOTOOLCHAIN','CC') {
    $entry[$key]=[Environment]::GetEnvironmentVariable($key,'Process')
}
function Invoke-OrbitGo {
    & go @args
    if ($LASTEXITCODE) { throw "Go failed on $($args[0])" }
}
try {
    if (!(Get-Command go -ErrorAction SilentlyContinue)) { throw 'Install Go 1.26.4 and add it to PATH.' }
    $env:GOOS='windows'
    $env:GOARCH='amd64'
    $env:CGO_ENABLED='0'
    $env:GOWORK='off'
    $env:GOTOOLCHAIN='local'
    if ($GoPath) { $env:GOPATH = (Resolve-Path -LiteralPath $GoPath).Path }
    $options = @()
    if ($Desktop) { $options = @('--wintun',(Resolve-Path -LiteralPath $WintunArchive).Path) }
    if ($Android) {
        $cc = (Resolve-Path -LiteralPath "$Ndk/toolchains/llvm/prebuilt/windows-x86_64/bin/clang.exe").Path
    }
    python -X utf8 "$PSScriptRoot/prepare.py" $work @options
    if ($LASTEXITCODE) {throw "Transport build inputs missing or changed"}
    New-Item -ItemType Directory -Force $output | Out-Null
    Push-Location -LiteralPath $work
    try {
        $flags=@('-trimpath','-buildvcs=false','-mod=readonly','-ldflags','-s -w')
        if ($Desktop) {
            # The isolated ICE outage checks include real six-second waits.
            if ($Test) { Invoke-OrbitGo test -buildvcs=false -mod=readonly -timeout=150s -count=1 . }
            Invoke-OrbitGo build @flags -o OrbitTransport.exe .
            Copy-Item OrbitTransport.exe $output -Force
            Copy-Item Wintun-LICENSE.txt $output -Force
        }
        if ($Android) {
            # Adapt only an ephemeral dependency copy for recent Go runtimes.
            Invoke-OrbitGo mod download github.com/wlynxg/anet
            $module = Invoke-OrbitGo list -m -f '{{.Dir}}' github.com/wlynxg/anet
            if (-not $module) {throw 'anet module unavailable'}
            New-Item -ItemType Directory 'compat' | Out-Null
            Get-ChildItem -LiteralPath $module -File | Copy-Item -Destination compat
            $file = "$work/compat/interface_android.go"
            $filtered = [IO.File]::ReadAllLines($file) | Where-Object { $_ -notmatch 'go:linkname zoneCache|^var zoneCache|^\s*zoneCacheX?\.update\(' }
            [IO.File]::SetAttributes($file,[IO.FileAttributes]::Normal)
            [IO.File]::WriteAllLines($file,[string[]]$filtered,[Text.UTF8Encoding]::new($false))
            Invoke-OrbitGo mod edit '-replace=github.com/wlynxg/anet=./compat'
            $env:GOOS='android'
            $env:CGO_ENABLED='1'
            $targets = @('arm64:arm64-v8a:aarch64','amd64:x86_64:x86_64')
            if ($AllAndroidAbis) { $targets += 'arm:armeabi-v7a:armv7a','386:x86:i686' }
            foreach ($target in $targets) {
                $arch,$abi,$triple = $target.Split(':')
                $env:GOARCH=$arch
                $env:CC='"'+$cc+'" --target='+$triple+'-linux-android26'
                Invoke-OrbitGo build @flags -buildmode=c-shared -o liborbit.so .
                New-Item -ItemType Directory -Force "$output/lib/$abi" | Out-Null
                Copy-Item liborbit.so "$output/lib/$abi" -Force
                Write-Output "Built $abi"
            }
        }
        Copy-Item THIRD_PARTY.txt $output -Force
    } finally { Pop-Location }
} finally {
    foreach ($key in $entry.Keys) { [Environment]::SetEnvironmentVariable($key,$entry[$key],'Process') }
    if ($KeepBuildDirectory) {
        Write-Output "Retained isolated build files in $work"
    } elseif (Test-Path -LiteralPath $work) {
        $item = Get-Item -LiteralPath $work
        $expected = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
        if ($item.Parent.FullName -eq $expected -and $item.Name -match '^orbit-net-[0-9a-f]{32}$' -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $item.FullName -Recurse -Force
        }
    }
}
