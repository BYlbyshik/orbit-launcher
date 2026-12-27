using System;
using System.IO;
using Microsoft.Win32;
using Orbit;

// Use only the temporary installation and HKCU subtree owned by the test setup.
var id = Guid.ParseExact(args[0], "N").ToString("N");
var testRoot = Path.Combine(Path.GetTempPath(), "OrbitSetupTests", id);
var folder = Path.Combine(testRoot, "Мои приложения", "Orbit test");
var app = Path.Combine(folder, "Orbit.exe");
var marker = Path.Combine(folder, "orbit-install.txt");
var registration = @"Software\OrbitSetupTests\" + id;
using var key = Registry.CurrentUser.OpenSubKey(registration, writable: true)
    ?? throw new Exception("Test registration missing");
void Expect(bool matched)
{
    if (OrbitInstallation.Matches(folder + "\\", app, registration) != matched)
        throw new Exception("Unexpected installation detection. Expected " + matched);
}
Expect(true);
if (OrbitInstallation.Matches(folder, Path.Combine(testRoot, "Orbit.exe"), registration) ||
    OrbitInstallation.Matches(folder, app, registration + @"\absent"))
    throw new Exception("Portable process accepted as an installed application");
void Mismatch(string name, string replacement)
{
    var before = (string)key.GetValue(name)!;
    try { key.SetValue(name, replacement); Expect(false); }
    finally { key.SetValue(name, before); }
}
Mismatch("InstallLocation", testRoot);
Mismatch("UninstallString", key.GetValue("UninstallString") + " --quiet");
Mismatch("UninstallString", "\"" + Path.Combine(testRoot, "OrbitUninstall.exe") + "\"");
var identity = File.ReadAllText(marker);
try { File.WriteAllText(marker, "Unrelated"); Expect(false); }
finally { File.WriteAllText(marker, identity); }
Expect(true);
Console.WriteLine("PASS custom installed path, wrong registration, marker, portable copy and unexpected command");
