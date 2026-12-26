#requires -Version 7.4
# Prepare a disposable -PhoneRelay test tree. Never writes to the original project.
# Run mobile/android/Build-Preview.ps1 -Isolated with -Output under the returned
# directory. Install with -g only in a clean OrbitPanel28 Android 14 AVD launched
# with -no-audio -camera-front emulated -camera-back emulated. Then use its own
# tests/Check-GameMobile.ps1 -Isolated -PhoneRelay -VirtualCameras
# -AllowEmulatorProjection -Adb <sdk adb> -AdbPort <private port> -Serial <loopback>.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-relay-recovery-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work,"$work/Installer","$work/tests","$work/mobile","$work/artifacts"
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $work
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets',
        'Installer/LoginStartup.cs','mobile/android','artifacts/packages') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination (Join-Path $work $file) -Recurse
}
Get-ChildItem -LiteralPath $PSScriptRoot -File |
    Where-Object { $_.Extension -in '.ps1','.cs','.js','.java' } | Copy-Item -Destination "$work/tests"

function Set-ProjectionFixture([string]$file, [string]$anchor, [string]$patch) {
    $source = [IO.File]::ReadAllText($file)
    if ($source.IndexOf($anchor) -lt 0 -or $source.IndexOf($anchor) -ne $source.LastIndexOf($anchor)) {
        throw "Unexpected source in $file"
    }
    [IO.File]::WriteAllText($file, $source.Replace($anchor, $patch))
}
$java = "$work/mobile/android/src/dev/orbit/launcher/mobile"
# Lose every callback from the first landscape reader, including on an otherwise
# static screen. Only the replacement reader in the same grant may deliver frames.
Set-ProjectionFixture "$java/ScreenProjectionService.java" 'if (image == null) return;' @'
if (image == null) return;
            if (width > height && retrySurfaceAt != 0) {
                image.close();
                return;
            }
'@
# Keep the real AudioRecord lifecycle. Discard its samples in the isolated guest.
# The decoded signal can be nonzero only AFTER recovering from the injected fault.
Set-ProjectionFixture "$java/ProjectionAudio.java" 'private long sequence, lastFetch, retryAfter;' @'
private long sequence, lastFetch, retryAfter;
    private int fixturePackets;
'@
Set-ProjectionFixture "$java/ProjectionAudio.java" 'publish(samples);' @'
if (++fixturePackets == 5) throw new IllegalStateException("Synthetic AudioRecord loss");
                    for (int i = 0; i < samples.length; i++) {
                        samples[i] = fixturePackets < 5 ? (short) 0 : (short) (3600 * Math.sin(Math.PI * (i / 2) / 24));
                    }
                    publish(samples);
'@
# The standard relay fixture mutes every WebView and denies capture permissions.
# RTP packets alone cannot distinguish the synthetic signal from encoded silence.
Set-ProjectionFixture "$work/tests/PhoneRelayChecks.cs" 'int running = await Count(first), sound = await Count(first, audio: true);' @'
async Task<double> ScreenEnergy()
        {
            await View(first, "(() => { window.fixtureEnergy = null; const track=p.screenAudio.srcObject.getAudioTracks()[0]; " +
                "p.connection.getStats(track).then(stats => window.fixtureEnergy = [...stats.values()].find(s => s.type === 'inbound-rtp')?.totalAudioEnergy ?? -1); })()");
            await Await(async () => await first.Probe("window.fixtureEnergy !== null") == "true", "projection energy stats");
            return double.Parse(await first.Probe("window.fixtureEnergy"), System.Globalization.CultureInfo.InvariantCulture);
        }
        double baseline = await ScreenEnergy();
        Require(baseline >= 0, "missing inbound screen audio energy");
        await Await(async () => await ScreenEnergy() - baseline > .0005, "audible signal after recorder restart");
        Console.WriteLine("Recovered synthetic screen audio and decoded a fresh landscape frame.");
        int running = await Count(first), sound = await Count(first, audio: true);
'@
Write-Output $work
