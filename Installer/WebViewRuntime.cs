using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Orbit;

static partial class Setup
{
    const string WebViewDownload = "https://developer.microsoft.com/microsoft-edge/webview2/#download";

    // Optional prerequisite. Never run as part of uninstall or the test harness.
    static string InstallWebView()
    {
#if TEST_PATHS
        return Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_WEBVIEW") == "offline"
            ? "Нет подключения к Microsoft." : "";
#elif UNINSTALL
        return "";
#else
        if (WebViewRegistration.VersionText().Length > 0) return "";
        const string name = "MicrosoftEdgeWebview2Setup.exe";
        string directory = Path.Combine(Path.GetTempPath(), "OrbitWebView2-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(directory, name);
        bool created = false;
        try
        {
            Directory.CreateDirectory(directory);
            RequireOrdinaryFolder(directory);
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (resource == null) return "Не найден установщик WebView2.";
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    resource.CopyTo(output);
                }
                resource.Position = 0;
                // Keep a read lock between verifying the extracted file and starting it.
                using (var handle = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var hash = SHA256.Create())
                {
                    if (BitConverter.ToString(hash.ComputeHash(handle)) != BitConverter.ToString(hash.ComputeHash(resource)))
                        return "Файл установки WebView2 повреждён.";
                    using (var task = Process.Start(new ProcessStartInfo(file, "/silent /install")
                    {
                        UseShellExecute = false, WorkingDirectory = directory, CreateNoWindow = true
                    }))
                    {
                        if (task == null) return "WebView2 не запустился.";
                        if (!task.WaitForExit(180000))
                            return "Установка WebView2 ещё не завершена.";
                        if (WebViewRegistration.VersionText().Length > 0) return "";
                        return task.ExitCode == 0 ? "WebView2 пока не обнаружен." :
                            "Ошибка WebView2 · 0x" + task.ExitCode.ToString("X8");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!IsPathError(ex) && !(ex is System.ComponentModel.Win32Exception) && !(ex is CryptographicException)) throw;
            return "Не удалось запустить установщик WebView2 · 0x" + ex.HResult.ToString("X8");
        }
        finally
        {
            try { if (created) { File.Delete(file); Directory.Delete(directory, false); } }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
#endif
    }
}
