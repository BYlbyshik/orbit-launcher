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
    $names=@{all='Orbit Complete';orbit='Orbit Launcher';transport='Orbit Messenger'}
    if ((Get-ItemPropertyValue $registration 'DisplayName') -ne $names[$Choice]) {throw 'Edition registration mismatch'}
    foreach ($edition in 'Orbit Launcher','Orbit Messenger') {
        $entry=Join-Path $custom "$edition.exe"
        $enabled=($Choice -eq 'all' -or $names[$Choice] -eq $edition)
        if ((Test-Path -LiteralPath $entry) -ne $enabled){throw "Wrong entry set for $Choice"}
        if ($enabled -and (Get-Item -LiteralPath $entry).VersionInfo.ProductName -ne 'Orbit Windows Entry'){
            throw "Wrong resource for $edition"
        }
        foreach($place in 'Desktop','Programs') {
            $item=Join-Path $testBase "$place/$edition.lnk"
            if ((Test-Path -LiteralPath $item) -ne $enabled){throw "Unexpected link state for $item"}
            if (!$enabled) {continue}
            $shortcut=$shell.CreateShortcut($item)
            if ($shortcut.TargetPath -ne $entry -or $shortcut.WorkingDirectory -ne $custom -or $shortcut.Arguments) {
                throw "Unexpected shortcut target for $edition"
            }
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
    $links=@(foreach($place in 'Desktop','Programs') {
        foreach ($name in 'Orbit','Orbit Launcher','Orbit Messenger') { Join-Path $testBase "$place/$name.lnk" }
    })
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

    # Exercise both real entry EXEs against a recorder in a separate folder.
    # No installed application or desktop profile is ever started.
    $entries=Join-Path $work 'Entry checks'
    $null=New-Item -ItemType Directory -Path $entries
    $recorder=Join-Path $entries 'Args.cs'
    [IO.File]::WriteAllText($recorder, 'class Args { static void Main(string[] args) { System.IO.File.WriteAllLines("command.txt", args); } }')
    & "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe "/out:$entries\Orbit.exe" $recorder
    if($LASTEXITCODE){throw 'Entry point recorder failed to build'}
    foreach($name in 'Launcher','Messenger') {
        Copy-Item -LiteralPath "$custom/Orbit $name.exe" -Destination $entries
        Invoke-OrbitTestInstaller "$entries/Orbit $name.exe" @('--unexpected')
        $marker=Join-Path $entries 'command.txt'
        $deadline=[DateTime]::UtcNow.AddSeconds(6)
        while (!(Test-Path -LiteralPath $marker) -and [DateTime]::UtcNow -lt $deadline) {Start-Sleep -Milliseconds 80}
        if (((Get-Content -Raw -LiteralPath $marker).Trim()) -cne ('--'+$name.ToLowerInvariant())){throw "Incorrect $name action"}
        Remove-Item -LiteralPath $marker
    }
    Write-Output 'PASS Launcher and Messenger execute their own fixed commands with no argument forwarding'
    # Emulate an older installation that predates the component marker.
    Remove-Item -LiteralPath $selection
    $shell=New-Object -ComObject WScript.Shell
    foreach($place in 'Desktop','Programs') {
        foreach ($name in 'Orbit Launcher','Orbit Messenger') {
            Remove-Item -LiteralPath (Join-Path $testBase "$place/$name.lnk")
        }
        $oldLink=$shell.CreateShortcut((Join-Path $testBase "$place/Orbit.lnk"))
        $oldLink.TargetPath=$installed
        $oldLink.Save()
    }
    if ((Get-FileHash $old).Hash -ne (Get-FileHash $installed).Hash) {throw 'Previous payload mismatch'}
    [IO.File]::WriteAllText($keep,$id)
    Invoke-OrbitTestInstaller $newSetup @('--update','--quiet')
    if ((Get-FileHash $new).Hash -ne (Get-FileHash $installed).Hash) {throw 'Updated payload mismatch'}
    if ((Get-ItemPropertyValue $registration 'DisplayVersion') -ne $Version) {throw 'Registered version mismatch'}
    if ([IO.File]::ReadAllText((Join-Path $testBase 'launch.txt')) -ne $installed) {throw 'Unexpected relaunch path'}
    Confirm-OrbitSelection 'all'
    Write-Output "PASS isolated legacy upgrade to $Version, custom folder, shortcuts, app hash and relaunch target"
    if ($links | Where-Object { (Split-Path -Leaf $_) -eq 'Orbit.lnk' -and (Test-Path -LiteralPath $_) }) {throw 'Legacy shortcut left behind'}
    Invoke-OrbitTestInstaller $newSetup @('--edition','launcher','--test-select','orbit','orbit')
    Confirm-OrbitSelection 'orbit'
    Invoke-OrbitTestInstaller $newSetup @('--update','--quiet')
    Confirm-OrbitSelection 'orbit'
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--components','invalid') 1
    Invoke-OrbitTestInstaller $newSetup @('--update','--quiet','--components','all') 1
    Confirm-OrbitSelection 'orbit'
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--edition','messenger') 1
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--update','--edition','launcher') 1
    $conflict=Join-Path $testBase 'Desktop/Orbit Messenger.lnk'
    $other=$shell.CreateShortcut($conflict)
    $other.TargetPath=$keep
    $other.Save()
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--components','all') 1
    if ($shell.CreateShortcut($conflict).TargetPath -ne $keep){throw 'Unrelated shortcut replaced'}
    Remove-Item -LiteralPath $conflict
    Confirm-OrbitSelection 'orbit'
    Invoke-OrbitTestInstaller $newSetup @('--edition','messenger','--test-select','transport','transport')
    Confirm-OrbitSelection 'transport'
    Invoke-OrbitTestInstaller $newSetup @('--update')
    Confirm-OrbitSelection 'transport'
    Invoke-OrbitTestInstaller $newSetup @('--edition','complete','--test-select','all','all')
    Confirm-OrbitSelection 'all'
    if (Test-Path -LiteralPath (Join-Path $testBase 'recommendations.txt')) {throw 'Unexpected recommendation'}
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--components','orbit')
    Invoke-OrbitTestInstaller $newSetup @('--quiet')
    Confirm-OrbitSelection 'orbit'
    [IO.File]::WriteAllText($selection,'broken')
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--update') 1
    if([IO.File]::ReadAllText($selection) -cne 'broken'){throw 'Unexpected feature change after a damaged profile'}
    Invoke-OrbitTestInstaller $newSetup @('--quiet','--test-select','orbit','transport')
    Confirm-OrbitSelection 'transport'
    Write-Output 'PASS all editions, Bulba preselection, preserved updates, damaged profile repair and shortcut protection'
    Invoke-OrbitTestInstaller $remove @('--quiet')
    $until=[DateTime]::UtcNow.AddSeconds(25)
    while ((Test-Path $registration) -and [DateTime]::UtcNow -lt $until) {Start-Sleep -Milliseconds 180}
    foreach($item in ($links+@($registration,$installed,$remove,$selection,"$custom/Orbit Messenger.exe","$custom/Orbit Launcher.exe"))){if (Test-Path $item){throw 'Removal incomplete'}}
    if ([IO.File]::ReadAllText($keep) -ne $id){throw 'Unrelated file was changed'}
    Write-Output 'PASS isolated removal retained unrelated data'
} finally {
    $env:ORBIT_SETUP_TEST_ID=$priorId
}
