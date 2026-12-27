# Tests a pair of existing, trusted Orbit packages without entering the real profile.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Previous,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
$priorId=$env:ORBIT_SETUP_TEST_ID
$id=[Guid]::NewGuid().ToString('N')
$testBase=Join-Path ([IO.Path]::GetTempPath()) "OrbitSetupTests\$id"
$work=Join-Path ([IO.Path]::GetTempPath()) "OrbitUpgrade-$id"
$registration="HKCU:\Software\OrbitSetupTests\$id"
if((Test-Path -LiteralPath $testBase) -or (Test-Path -LiteralPath $registration)) {throw 'Test path already exists'}
$null=New-Item -ItemType Directory -Path $work
$env:ORBIT_SETUP_TEST_ID=$id

function Export-OrbitPayload([string]$Installer,[string]$Name) {
    $package=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Installer)))
    $payload=Join-Path $work "$Name.exe"
    foreach ($resource in 'Orbit.exe','OrbitUninstall.exe','Orbit.Version.txt') {
        $inputStream=$package.GetManifestResourceStream($resource)
        if(!$inputStream -or $inputStream.Length -lt 1){throw "Missing $resource"}
        try {
            if ($resource -eq 'Orbit.exe') {
                $destination=[IO.File]::Open($payload,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
                try {$inputStream.CopyTo($destination)} finally {$destination.Dispose()}
            }
            if ($resource -eq 'Orbit.Version.txt') {
                $embedded=[IO.StreamReader]::new($inputStream).ReadToEnd()
            }
        } finally {$inputStream.Dispose()}
    }
    if ($embedded -ne (Get-Item -LiteralPath $payload).VersionInfo.ProductVersion){throw 'Version resource mismatch'}
    return $payload
}
function Invoke-OrbitTestInstaller([string]$Path,[string[]]$Options,[int]$ExpectedCode=0) {
    $process=Start-Process -FilePath $Path -WindowStyle Hidden -WorkingDirectory $work -PassThru -ArgumentList $Options
    if (!$process.WaitForExit(45000) -or $process.ExitCode -ne $ExpectedCode){throw "Unexpected installer result $($process.ExitCode) for $Options"}
}
function Confirm-OrbitSelection([string]$Choice) {
    if ([IO.File]::ReadAllText($selection) -cne $Choice){throw "Expected component selection $Choice"}
    if ((Get-ItemPropertyValue $registration 'InstallLocation') -ne $custom) {throw 'Custom root lost'}
    if (Get-ChildItem -LiteralPath $custom -Filter '*.pending') {throw 'Pending setup file left behind'}
    $shell=New-Object -ComObject WScript.Shell
    foreach($item in $links) {
        if (!(Test-Path -LiteralPath $item)){throw 'Missing shortcut'}
        $shortcut=$shell.CreateShortcut($item)
        if ($shortcut.TargetPath -ne $installed -or $shortcut.WorkingDirectory -ne $custom -or $shortcut.Arguments) {
            throw 'Unexpected shortcut target'
        }
    }
}
try {
    $old=Export-OrbitPayload $Previous 'older'
    $new=Export-OrbitPayload $Candidate 'candidate'
    if ((Get-Item -LiteralPath $new).VersionInfo.ProductVersion -ne $Version) {throw 'Candidate version mismatch'}
    $oldSetup=Join-Path $work 'previous-test.exe'
    $newSetup=Join-Path $work 'new-test.exe'
    & "$root/Build-Installer.ps1" -TestBuild -ApplicationPayload $old -OutputPath $oldSetup | Out-Null
    & "$root/Build-Installer.ps1" -TestBuild -ApplicationPayload $new -OutputPath $newSetup | Out-Null
    $custom=Join-Path $testBase 'Мои приложения\Orbit test'
    $installed=Join-Path $custom 'Orbit.exe'
    $remove=Join-Path $custom 'OrbitUninstall.exe'
    $keep=Join-Path $custom 'keep.user'
    $selection=Join-Path $custom 'Orbit.components'
    $recommendations=Join-Path $testBase 'recommendations.txt'
    $links=@((Join-Path $testBase 'Desktop/Orbit.lnk'),(Join-Path $testBase 'Programs/Orbit.lnk'))
    Invoke-OrbitTestInstaller $oldSetup @('--quiet','--desktop-shortcut','--target',('"'+$custom+'"'))
    Confirm-OrbitSelection 'all'
    $probe=Join-Path $work 'Detection.csproj'
    $project='<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework><OutputType>Exe</OutputType><Nullable>enable</Nullable><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>'
    [IO.File]::WriteAllText($probe,$project)
    Copy-Item -LiteralPath "$root/OrbitInstallation.cs","$PSScriptRoot/InstallationChecks.cs" -Destination $work
    dotnet build $probe --source $work -v:q
    if($LASTEXITCODE){throw 'Setup detection probe build failed'}
    dotnet "$work/bin/Debug/net8.0-windows/Detection.dll" $id
    if($LASTEXITCODE){throw 'Setup detection probe failed'}
    # Emulate an older installation that predates the component marker.
    Remove-Item -LiteralPath $selection
    if ((Get-FileHash $old).Hash -ne (Get-FileHash $installed).Hash) {throw 'Previous payload mismatch'}
    [IO.File]::WriteAllText($keep,$id)
    Invoke-OrbitTestInstaller $newSetup @('--update','--quiet')
    if ((Get-FileHash $new).Hash -ne (Get-FileHash $installed).Hash) {throw 'Updated payload mismatch'}
    if ((Get-ItemPropertyValue $registration 'DisplayVersion') -ne $Version) {throw 'Registered version mismatch'}
    if ([IO.File]::ReadAllText((Join-Path $testBase 'launch.txt')) -ne $installed) {throw 'Unexpected relaunch path'}
    Confirm-OrbitSelection 'all'
    Write-Output "PASS isolated legacy upgrade to $Version, custom folder, shortcuts, app hash and relaunch target"
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--test-select','all','orbit')
    Confirm-OrbitSelection 'orbit'
    Invoke-OrbitTestInstaller $newSetup @('--update','--quiet')
    Confirm-OrbitSelection 'orbit'
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--components','invalid') 1
    Invoke-OrbitTestInstaller $newSetup @('--update','--quiet','--components','all') 1
    Confirm-OrbitSelection 'orbit'
    if(Test-Path -LiteralPath $recommendations){throw 'Recommendation opened without consent'}
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--test-select','orbit','transport','--test-aura')
    Confirm-OrbitSelection 'transport'
    if ((Get-Content -Raw -LiteralPath $recommendations).Trim() -cne 'https://github.com/BYlbyshik/AURA/releases') {throw 'Unexpected recommendation'}
    Invoke-OrbitTestInstaller $newSetup @('--update')
    Confirm-OrbitSelection 'transport'
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--test-select','transport','all','--test-launcher')
    Confirm-OrbitSelection 'all'
    $pages=@(Get-Content -LiteralPath $recommendations)
    if ($pages.Count -ne 2 -or $pages[1] -cne 'https://github.com/BYlbyshik/ImLauncher/releases'){throw 'Recommendation consent lost'}
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--components','orbit')
    Invoke-OrbitTestInstaller $newSetup @('--quiet')
    Confirm-OrbitSelection 'orbit'
    [IO.File]::WriteAllText($selection,'broken')
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--update') 1
    if([IO.File]::ReadAllText($selection) -cne 'broken'){throw 'Unexpected feature change after a damaged profile'}
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--test-select','orbit','transport')
    Confirm-OrbitSelection 'transport'
    Write-Output 'PASS all component choices, preserved quiet and manual updates, damaged profile repair and opt-in links'
    Invoke-OrbitTestInstaller $remove @('--quiet')
    $until=[DateTime]::UtcNow.AddSeconds(25)
    while ((Test-Path $registration) -and [DateTime]::UtcNow -lt $until) {Start-Sleep -Milliseconds 180}
    foreach($item in ($links+@($registration,$installed,$remove,$selection))){if (Test-Path $item){throw 'Removal incomplete'}}
    if ([IO.File]::ReadAllText($keep) -ne $id){throw 'Unrelated file was changed'}
    Write-Output 'PASS isolated removal retained unrelated data'
} finally {
    $env:ORBIT_SETUP_TEST_ID=$priorId
}
