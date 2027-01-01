[CmdletBinding()]
param([string]$RuntimeVersion = '8.0.34',[string]$TransportImage,[switch]$PhoneRoom,[string]$ContactServer,
    [switch]$CallRecovery)
$ErrorActionPreference = 'Stop'
if ($CallRecovery -and ($PhoneRoom -or $ContactServer)) { throw 'Run -CallRecovery as a separate desktop check.' }
$root = Split-Path -Parent $PSScriptRoot
$hostImage = Join-Path $root 'artifacts/transport/OrbitTransport.exe'
if ($TransportImage) { $hostImage = (Resolve-Path -LiteralPath $TransportImage).Path }
if (!(Test-Path -LiteralPath $hostImage -PathType Leaf)) { throw 'Build the desktop transport core first.' }

# The test never enters Orbit.Program or DesktopPreview. It uses a hidden,
# non-activating WPF window, a fresh WebView2 profile and a local-only child.
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-link-check-' + [guid]::NewGuid().ToString('N'))
$code = Join-Path $work 'src'
$out = Join-Path $work 'out'
New-Item -ItemType Directory -Path (Join-Path $code 'Installer'),(Join-Path $code 'artifacts/transport') | Out-Null
Write-Output "Transport checks: $work"
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $code
foreach ($file in 'Orbit.csproj','Orbit.manifest','GameConsoleWindow.xaml','GameIsland.xaml','Assets') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $code -Recurse
}
Copy-Item -LiteralPath (Join-Path $root 'Installer/LoginStartup.cs') -Destination (Join-Path $code 'Installer')
Copy-Item -LiteralPath $hostImage -Destination (Join-Path $code 'artifacts/transport')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'TransportChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NetworkBotChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NetworkSignalChecks.cs') -Destination $code
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NetworkSlotChecks.cs') -Destination $code
$directChecks = Join-Path $PSScriptRoot 'DirectControlsChecks.cs'
Copy-Item -LiteralPath $directChecks -Destination $code
# Capture the synthetic MCP conversation without activating a foreground window.
$mcpWindow = Join-Path $code 'NetworkMcpWindow.cs'
$mcpSource = [IO.File]::ReadAllText($mcpWindow).Replace('draft.Focus();', '{ /* Synthetic input never takes focus. */ }').Replace('dialog.Show();',
    'Native.MakeOverlayClickThrough(new System.Windows.Interop.WindowInteropHelper(dialog).EnsureHandle()); dialog.Show();')
if (!$mcpSource.Contains('Owner = Host, Title =')) { throw 'Check the MCP window fixture.' }
[IO.File]::WriteAllText($mcpWindow, $mcpSource.Replace('Owner = Host, Title =',
    'Opacity = 0, ShowActivated = false, IsHitTestVisible = false, Owner = Host, Title ='))
# The isolated fixtures present the same P-256 proof as Android, with
# the desktop-only native pipe absent. Use the actual OG3 transport.
if ($PhoneRoom) {
    $identity=Join-Path $code 'RoomChatIdentity.cs'
    $source=[IO.File]::ReadAllText($identity)
    $source=$source.Replace('Id, "windows");','Id, "android");').Replace('signature, "windows"));','signature, "android"));')
    [IO.File]::WriteAllText($identity,$source)
    $connections=Join-Path $code 'OrbitChatConnections.cs'
    [IO.File]::WriteAllText($connections,[IO.File]::ReadAllText($connections).Replace(
        'Host.AttachChat(key,endpoint,mesh.Room,m.ID);','// No native pipe on Android.'))
}
$actions = Join-Path $code 'SystemActions.cs'
[IO.File]::WriteAllText($actions, [IO.File]::ReadAllText($actions).Replace('Environment.UserName','"Test user"'))
New-Item -ItemType Directory -Path (Join-Path $code 'Transport') | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'Transport/desktop-bridge.js') -Destination (Join-Path $code 'Transport')
Copy-Item -LiteralPath (Join-Path $root 'Transport/desktop-theme.css') -Destination (Join-Path $code 'Transport')
Copy-Item -LiteralPath (Join-Path $root 'Transport/desktop-compose.js') -Destination (Join-Path $code 'Transport')
$source = Join-Path $code 'TransportWindow.cs'
$text = [IO.File]::ReadAllText($source)
foreach ($pair in @(

    @('Navigate(active, page, environment, endpoint, room);','if (room == null) await ObservePage(page.CoreWebView2); Navigate(active, page, environment, endpoint, room);'),
    # Give the second test computer its own directory and one writer. Production
    # still has a single group profile, guarded by its original semaphore.
    @('readonly bool group;', 'readonly bool group; readonly bool guest = TransportChecks.Guest; static readonly SemaphoreSlim guestWriter = new(1,1), guestDirectWriter = new(1,1);'),
    @('writer = group ? groupWriter : directWriter;', 'writer = group ? (guest ? guestWriter : groupWriter) : (guest ? guestDirectWriter : directWriter);'),
    @('group ? NetworkSlot.Folder(groupSlot)', 'group ? (guest ? Path.Combine(Catalog.Data,"group-guest") : NetworkSlot.Folder(groupSlot))'),
    @('Path.Combine(Catalog.Data,"Transport");','Path.Combine(Catalog.Data,guest ? "TransportGuest" : "Transport");'),
    @('using var process = Launch(stop.Token);','using var process = Launch(stop.Token); TransportChecks.Record(process);')
)) {
    if (!$text.Contains($pair[0])) { throw 'Transport harness needs updated observation points.' }
    $text = $text.Replace($pair[0],$pair[1])
}
[IO.File]::WriteAllText($source,$text)
if ($ContactServer) {
    Copy-Item -LiteralPath $ContactServer -Destination (Join-Path $work 'Coordinator.exe')
    # Render the actual shared settings from a synthetic chat profile. Keep
    # the fixture hidden, with no user input, bot calls or installed profiles.
    $settings = Join-Path $code 'ContactSettings.cs'
    $inputText = [IO.File]::ReadAllText($settings)
    $show = 'return dialog.ShowDialog()==true;'
    if (!$inputText.Contains($show)) {throw 'Update the shared coordinator dialog fixture'}
    [IO.File]::WriteAllText($settings,$inputText.Replace($show,
        'return TransportWindow.PreviewCoordination(dialog, enabled, restore, bot, mode);'))
    $client = Join-Path $code 'ContactConnections.cs'
    [IO.File]::WriteAllText($client,[IO.File]::ReadAllText($client).Replace('stun:stun.l.google.com:19302',''))
}
# Exercise the real call WebViews with an oscillator. Deny hardware access in
# the native host as well, even if a future JS change bypasses the fixture.
$script = Join-Path $code 'Assets/LocalCall/call.js'
$media = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'GameChatMedia.js'))
[IO.File]::WriteAllText($script, $media + [Environment]::NewLine + [IO.File]::ReadAllText($script))
$call = Join-Path $code 'LocalCallBrowser.cs'
$test = [IO.File]::ReadAllText($call)
foreach ($change in @(
    @('args.State = allowed ?', 'args.State = allowed && args.PermissionKind == CoreWebView2PermissionKind.Autoplay ?'),
    @('browser.ScreenCaptureStarting += (_, args) => args.Cancel = !ready || settingsOnly || args.OriginalSourceFrameInfo.Source != Page;',
      'browser.IsMuted = true; browser.ScreenCaptureStarting += (_, args) => args.Cancel = true;'),
    @('window.Opacity = options.Opacity / 100d;', 'window.Opacity = 0;')
)) {
    if (!$test.Contains($change[0])) { throw 'Call fixture needs updated device guards.' }
    $test = $test.Replace($change[0],$change[1])
}
[IO.File]::WriteAllText($call, $test)
$project = Join-Path $code 'Orbit.csproj'
# Exercise the real message actions without reading or changing the user's clipboard.
$chat = Join-Path $code 'LocalChatAppearance.cs'
$source = [IO.File]::ReadAllText($chat)
if (!$source.Contains('Clipboard.SetText(text);')) {throw 'Update chat clipboard fixture'}
[IO.File]::WriteAllText($chat,$source.Replace('Clipboard.SetText(text);','TransportChecks.Copied = text;'))
# Use fictitious adapter labels for the network settings screenshot.
$picker = Join-Path $code 'NetworkRouteWindow.cs'
$source = [IO.File]::ReadAllText($picker)
if (!$source.Contains('NetworkRoutePreference.Available()')) {throw 'Update route fixture'}
[IO.File]::WriteAllText($picker,$source.Replace('NetworkRoutePreference.Available()',
    'new NetworkRoutePreference.Choice[] { new(Guid.NewGuid(),"Ethernet","\uE839"),new(Guid.NewGuid(),"Wi-Fi","\uE701") }'))
$packages = Join-Path $root 'artifacts/packages'
$properties = @('-r','win-x64',"-p:OrbitRuntimeVersion=$RuntimeVersion",'-p:TargetLatestRuntimePatch=true',
    '-p:Configuration=Release','-p:SelfContained=true','-p:StartupObject=Orbit.TransportChecks',
    '-p:OrbitTransport=true','-p:UseSharedCompilation=false')
dotnet restore $project @properties --packages $packages --source $packages
if ($LASTEXITCODE) { throw 'Local .NET packages for the desktop preview are required.' }
dotnet build $project @properties --output $out --no-restore --nologo -v:q
if ($LASTEXITCODE) { throw 'Transport harness build failed.' }
$arguments = @('--transport-check')
if ($PhoneRoom) { $arguments += '--mobile-room-check' }
if ($CallRecovery) { $arguments += '--call-recovery' }
$proc = Start-Process -FilePath (Join-Path $out 'Orbit.exe') -ArgumentList $arguments -WorkingDirectory $work -PassThru -WindowStyle Hidden
if (!$proc.WaitForExit(145000)) {
    if (!$proc.HasExited) { $proc.Kill() }
    throw "Transport checks timed out in $work"
}
$report = Join-Path $work 'report.txt'
if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
if ($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)) { throw "Transport checks failed in $work" }
