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
function Invoke-OrbitTestInstaller([string]$Path,[string[]]$Options) {
    $process=Start-Process -FilePath $Path -WindowStyle Hidden -WorkingDirectory $work -PassThru -ArgumentList $Options
    if (!$process.WaitForExit(45000) -or $process.ExitCode -ne 0){throw "Test setup did not complete successfully ($Path)"}
}
try {
    $old=Export-OrbitPayload $Previous 'older'
    $new=Export-OrbitPayload $Candidate 'candidate'
    if ((Get-Item -LiteralPath $new).VersionInfo.ProductVersion -ne $Version) {throw 'Candidate version mismatch'}
    $oldSetup=Join-Path $work 'previous-test.exe'
    $newSetup=Join-Path $work 'new-test.exe'
    & "$root/Build-Installer.ps1" -TestBuild -ApplicationPayload $old -OutputPath $oldSetup | Out-Null
    & "$root/Build-Installer.ps1" -TestBuild -ApplicationPayload $new -OutputPath $newSetup | Out-Null
    Invoke-OrbitTestInstaller $oldSetup @('--quiet','--desktop-shortcut')
    $installed=Join-Path $testBase 'Orbit\Orbit.exe'
    $remove=Join-Path $testBase 'Orbit\OrbitUninstall.exe'
    $keep=Join-Path $testBase 'Orbit\keep.user'
    if ((Get-FileHash $old).Hash -ne (Get-FileHash $installed).Hash) {throw 'Previous payload mismatch'}
    [IO.File]::WriteAllText($keep,$id)
    Invoke-OrbitTestInstaller $newSetup @('--update','--quiet')
    if ((Get-FileHash $new).Hash -ne (Get-FileHash $installed).Hash) {throw 'Updated payload mismatch'}
    if ((Get-ItemPropertyValue $registration 'DisplayVersion') -ne $Version) {throw 'Registered version mismatch'}
    if ([IO.File]::ReadAllText((Join-Path $testBase 'launch.txt')) -ne $installed) {throw 'Unexpected relaunch path'}
    $links=@((Join-Path $testBase 'Desktop/Orbit.lnk'),(Join-Path $testBase 'Programs/Orbit.lnk'))
    foreach($item in $links){if (!(Test-Path $item)){throw 'Missing shortcut'}}
    Write-Output "PASS isolated install, upgrade to $Version, shortcuts, app hash, registration and relaunch target"
    Invoke-OrbitTestInstaller $remove @('--quiet')
    $until=[DateTime]::UtcNow.AddSeconds(25)
    while ((Test-Path $registration) -and [DateTime]::UtcNow -lt $until) {Start-Sleep -Milliseconds 180}
    foreach($item in ($links+@($registration,$installed,$remove))){if (Test-Path $item){throw 'Removal incomplete'}}
    if ([IO.File]::ReadAllText($keep) -ne $id){throw 'Unrelated file was changed'}
    Write-Output 'PASS isolated removal retained unrelated data'
} finally {
    $env:ORBIT_SETUP_TEST_ID=$priorId
}
