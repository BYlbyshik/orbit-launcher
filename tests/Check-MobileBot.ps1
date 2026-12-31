# JVM loopback test. Requires JDK 17+ (javac, java, keytool) and no Android SDK.
# Supply -AndroidJsonJar for a fully offline run. Otherwise only the pinned
# Android JSON dependency is fetched. Nothing is installed in Android or Windows.
[CmdletBinding()]
param([string]$AndroidJsonJar)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'mobile/android/src/dev/orbit/launcher/mobile'
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-mobile-bot-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$json = Join-Path $work 'android-json.jar'
if ($AndroidJsonJar) {
    Copy-Item -LiteralPath $AndroidJsonJar -Destination $json
} else {
    $url = 'https://repo.maven.apache.org/maven2/com/vaadin/external/google/android-json/0.0.20131108.vaadin1/android-json-0.0.20131108.vaadin1.jar'
    Invoke-WebRequest -Uri $url -OutFile $json -TimeoutSec 30
}
if ((Get-FileHash -LiteralPath $json -Algorithm SHA256).Hash -ne 'DFB7BAE2F404CFE0B72B4D23944698CB716B7665171812A0A4D0F5926C0FAC79') {
    throw 'Unexpected Android JSON dependency digest.'
}
$sources = @(
    (Join-Path $src 'InternetContact.java')
    (Join-Path $src 'CoordinatorOptions.java')
    (Join-Path $src 'LanContact.java')
    (Join-Path $src 'ContactApi.java')
    (Join-Path $PSScriptRoot 'MobileContactChecks.java')
    (Join-Path $src 'MobileBotClient.java')
    (Join-Path $src 'MobileBotHttp.java')
    (Join-Path $src 'NetworkSignal.java')
    (Join-Path $src 'MobileCoordinationWire.java')
    (Join-Path $src 'MobileResume.java')
    (Join-Path $PSScriptRoot 'MobileCoordinationChecks.java')
    (Join-Path $PSScriptRoot 'MobileBotChecks.java')
)
javac --release 11 -encoding UTF-8 -cp $json -d $work @sources
if ($LASTEXITCODE) {throw 'Mobile bot checks did not compile.'}
java -cp ($work + [IO.Path]::PathSeparator + $json) dev.orbit.launcher.mobile.MobileContactChecks
if ($LASTEXITCODE) {throw 'Mobile contact checks failed.'}
java -cp ($work + [IO.Path]::PathSeparator + $json) dev.orbit.launcher.mobile.MobileCoordinationChecks
if ($LASTEXITCODE) {throw 'Mobile coordination checks failed.'}
$key = Join-Path $work 'loopback.p12'
$pass = [guid]::NewGuid().ToString('N')
try {
    # The fixture terminates TLS locally but must present the name that the
    # production client verifies. Trust is confined to this single test JVM.
    keytool -genkeypair -alias localhost -keyalg EC -groupname secp256r1 -storetype PKCS12 -storepass $pass -keystore $key -dname 'CN=localhost' -ext 'SAN=DNS:localhost,DNS:api.telegram.org' -validity 1
    if ($LASTEXITCODE) {throw 'Temporary TLS certificate generation failed.'}
    $options = @("-Djavax.net.ssl.keyStore=$key", "-Djavax.net.ssl.keyStorePassword=$pass",
        "-Djavax.net.ssl.trustStore=$key", "-Djavax.net.ssl.trustStorePassword=$pass")
    java @options -cp ($work + [IO.Path]::PathSeparator + $json) dev.orbit.launcher.mobile.MobileBotChecks
    if ($LASTEXITCODE) {throw 'Mobile bot checks failed.'}
} finally {
    if (Test-Path -LiteralPath $key) {Remove-Item -LiteralPath $key -Force}
}
