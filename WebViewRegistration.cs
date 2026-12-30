using System;
using System.IO;
using Microsoft.Win32;

namespace Orbit
{
    // Orbit and its installer are both x64. WebView2 may be installed per
    // machine or only for the current Windows user.
    internal static class WebViewRegistration
    {
        const string Client = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

        internal static string VersionText()
        {
#if TEST_PATHS
            return Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_WEBVIEW") == "present" ? "159.0.4402.78" : "";
#else
            string machine = Read(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\");
            return machine.Length > 0 ? machine : Read(Registry.CurrentUser, @"Software\");
#endif
        }

        static string Read(RegistryKey root, string prefix)
        {
            try
            {
                using (var key = root.OpenSubKey(prefix + Client))
                {
#if NET8_0_OR_GREATER
                    Version? version;
#else
                    Version version;
#endif
                    if (key != null && Version.TryParse(Convert.ToString(key.GetValue("pv")), out version)
                        && version > new Version(0, 0, 0, 0)) return version.ToString();
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            return "";
        }
    }
}
