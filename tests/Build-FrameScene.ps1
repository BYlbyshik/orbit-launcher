[CmdletBinding()]
param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Frame timing requires Visual C++ x64.' }
$vc = Get-ChildItem (Join-Path $vs 'VC/Tools/MSVC') -Directory | Sort-Object Name -Descending | Select-Object -First 1
$sdk = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits/10'
$version = Get-ChildItem (Join-Path $sdk 'Include') -Directory | Where-Object {
    (Test-Path (Join-Path $_.FullName 'um/d3d11.h')) -and (Test-Path (Join-Path $sdk "Lib/$($_.Name)/um/x64/d3d11.lib"))
} | Sort-Object Name -Descending | Select-Object -First 1
if (!$version) { throw 'Frame timing requires the Windows SDK with Direct3D 11.' }
$compiler = Join-Path $vc.FullName 'bin/Hostx64/x64/cl.exe'
$inc = $version.FullName
$libs = Join-Path $sdk "Lib/$($version.Name)"
$source = Join-Path $PSScriptRoot 'OrbitFrameScene.cpp'
Push-Location -LiteralPath $Work
try {
    & $compiler /nologo /EHsc /O2 /W4 /std:c++17 /MT "/I$($vc.FullName)\include" "/I$inc\um" "/I$inc\shared" "/I$inc\winrt" "/I$inc\ucrt" $source /Fe:OrbitFrameScene.exe /link "/LIBPATH:$($vc.FullName)\lib\x64" "/LIBPATH:$libs\um\x64" "/LIBPATH:$libs\ucrt\x64" d3d11.lib d3dcompiler.lib user32.lib
    if ($LASTEXITCODE) { throw 'Frame scene build failed.' }
}
finally { Pop-Location }
