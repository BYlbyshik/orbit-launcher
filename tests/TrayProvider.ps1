param([Parameter(Mandatory)][string]$Code, [switch]$Tray)
$ErrorActionPreference = 'Stop'

# TrayRestoreChecks is included in every copy of the test project. Only -Tray
# substitutes these five native shell boundaries, never the UI Automation client.
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'TrayProviderChecks.cs') -Destination $Code
if (!$Tray) { return }

Set-FixtureSource 'TrayActivation.cs' 'shell.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)' 'TrayRestoreChecks.IsProvider(shell.Id)'
Set-FixtureSource 'TrayActivation.cs' '[DllImport("user32.dll")] static extern nint GetForegroundWindow();' 'static nint GetForegroundWindow() => TrayRestoreChecks.ProviderForeground();'
Set-FixtureSource 'TrayActivation.cs' '[DllImport("user32.dll")] static extern nint GetShellWindow();' 'static nint GetShellWindow() => TrayRestoreChecks.ProviderBar();'
Set-FixtureSource 'TrayActivation.cs' '[DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder buffer, int capacity);' 'static int GetClassName(nint window, StringBuilder buffer, int capacity) => TrayRestoreChecks.ProviderClass(window, buffer);'
Set-FixtureSource 'TrayActivation.cs' '[DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string cls, string? name);' 'static nint FindWindowEx(nint parent, nint after, string cls, string? name) => TrayRestoreChecks.ProviderFind(parent, after, cls);'
Set-FixtureSource 'TrayProviderChecks.cs' 'static bool ProviderEnabled => false;' 'static bool ProviderEnabled => true;'
