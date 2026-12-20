using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Orbit;

static class Setup
{
    const string AppMutex = @"Local\OrbitLauncher";
    const string StopEvent = @"Local\OrbitLauncher.Shutdown";
    const string UninstallExe = "OrbitUninstall.exe";
    const string AppExe = "Orbit.exe";
    const string Marker = "orbit-install.txt";
    const string Identity = "Orbit Launcher for Windows";
    const string RealKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OrbitLauncher";

    sealed class InstallPaths
    {
        public readonly string Root;
        public readonly string ShortcutFolder;
        public readonly string RegistryKey;

        public InstallPaths()
        {
#if TEST_PATHS
            Guid id;
            if (!Guid.TryParse(Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_ID"), out id))
                throw new InvalidOperationException("Set ORBIT_SETUP_TEST_ID for an isolated test.");
            string scope = Path.Combine(Path.GetTempPath(), "OrbitSetupTests", id.ToString("N"));
            Root = Path.Combine(scope, "Orbit");
            ShortcutFolder = Path.Combine(scope, "Programs");
            RegistryKey = @"Software\OrbitSetupTests\" + id.ToString("N");
#else
            Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Orbit");
            ShortcutFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Orbit Launcher");
            RegistryKey = RealKey;
#endif
        }

        public string App { get { return Path.Combine(Root, AppExe); } }
        public string Uninstaller { get { return Path.Combine(Root, UninstallExe); } }
        public string Shortcut { get { return Path.Combine(ShortcutFolder, "Orbit.lnk"); } }
        public string Ownership { get { return Path.Combine(Root, Marker); } }
        public bool IsInstalled { get { return File.Exists(Ownership) && File.ReadAllText(Ownership) == Identity; } }
    }

    [STAThread]
    static int Main(string[] args)
    {
        bool quiet = Array.IndexOf(args, "--quiet") >= 0;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            var paths = new InstallPaths();
#if UNINSTALL
            int pid;
            if (args.Length >= 2 && args[0] == "--worker" && int.TryParse(args[1], out pid))
            {
                try
                {
                    WaitForParent(pid);
                    Maintain(delegate { Remove(paths); });
                    if (!quiet) MessageBox.Show("Orbit удалён. Настройки и закрепления сохранены.", "Удаление Orbit",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally { CleanWorker(); }
            }
            else
            {
                if (!paths.IsInstalled) throw new InvalidOperationException("Установка Orbit не найдена.");
                if (!quiet && MessageBox.Show("Удалить Orbit с этого компьютера? Настройки и закрепления сохранятся.",
                    "Удаление Orbit", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return 0;
                StartWorker(quiet);
            }
#else
            bool update = Array.IndexOf(args, "--update") >= 0;
            bool startAtLogin = Array.IndexOf(args, "--autostart") >= 0;
            Action install = delegate
            {
                Install(paths);
                if (startAtLogin) SetStartup(paths, true);
                else MigrateStartup(paths);
            };
            if (update)
            {
                if (!paths.IsInstalled) throw new InvalidOperationException("Установленная версия Orbit не найдена.");
                Maintain(install);
                using (Process.Start(new ProcessStartInfo(paths.App) { UseShellExecute = true })) { }
            }
            else if (quiet) Maintain(install);
            else Application.Run(new InstallWindow(paths));
#endif
            return 0;
        }
        catch (Exception ex)
        {
            if (!quiet) MessageBox.Show(ex.Message, "Orbit", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    static void Maintain(Action action)
    {
        using (var app = new Mutex(false, AppMutex))
        {
            bool owned = Claim(app, 0);
            try
            {
                if (!owned)
                {
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        EventWaitHandle exit;
                        if (EventWaitHandle.TryOpenExisting(StopEvent, out exit))
                        {
                            using (exit) exit.Set();
                            break;
                        }
                        if (Claim(app, 0)) { owned = true; break; }
                        Thread.Sleep(100);
                    }

                    if (!owned) owned = Claim(app, 15000);
                    if (!owned) throw new IOException("Закройте Orbit через значок в трее и повторите.");
                }
                action();
            }
            finally { if (owned) app.ReleaseMutex(); }
        }
    }

    static bool Claim(Mutex mutex, int milliseconds)
    {
        try { return mutex.WaitOne(milliseconds); }
        catch (AbandonedMutexException) { return true; }
    }

    static void RequireOrdinaryFolder(string folder)
    {
        if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка установки является перенаправлением.");
    }

    static void Install(InstallPaths paths)
    {
        RequireOrdinaryFolder(paths.Root);
        Directory.CreateDirectory(paths.Root);
        if (!paths.IsInstalled)
        {
            if (Directory.GetFileSystemEntries(paths.Root).Length != 0)
                throw new IOException("Папка Orbit уже содержит файлы другой установки.");
            File.WriteAllText(paths.Ownership, Identity);
        }

        Extract(AppExe, paths.App);
        Extract(UninstallExe, paths.Uninstaller);
        CreateShortcut(paths);
        using (var key = Registry.CurrentUser.CreateSubKey(paths.RegistryKey))
        {
            key.SetValue("DisplayName", "Orbit");
            key.SetValue("DisplayVersion", FileVersionInfo.GetVersionInfo(paths.App).ProductVersion ?? "1.0");
            key.SetValue("DisplayIcon", Quote(paths.App) + ",0");
            key.SetValue("Publisher", "Orbit");
            key.SetValue("InstallLocation", paths.Root);
            key.SetValue("UninstallString", Quote(paths.Uninstaller));
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)((new FileInfo(paths.App).Length + new FileInfo(paths.Uninstaller).Length + 1023) / 1024),
                RegistryValueKind.DWord);
        }
    }

    static void Extract(string resource, string destination)
    {
        string staging = destination + ".pending";
        try
        {
            using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            {
                if (from == null) throw new InvalidDataException("Установочный файл повреждён.");
                using (var to = File.Create(staging)) from.CopyTo(to);
            }

            RetryFile(delegate
            {
                if (File.Exists(destination)) File.Replace(staging, destination, null);
                else File.Move(staging, destination);
            });
        }
        finally { File.Delete(staging); }
    }

    static void CreateShortcut(InstallPaths paths)
    {
        RequireOrdinaryFolder(paths.ShortcutFolder);
        Directory.CreateDirectory(paths.ShortcutFolder);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic shortcut = shell.CreateShortcut(paths.Shortcut);
        shortcut.TargetPath = paths.App;
        shortcut.WorkingDirectory = paths.Root;
        shortcut.Description = "Orbit";
        shortcut.Save();
    }

    static void Remove(InstallPaths paths)
    {
        RequireOrdinaryFolder(paths.Root);
        if (!paths.IsInstalled) throw new InvalidOperationException("Установка Orbit не найдена.");
        SetStartup(paths, false);
        RetryFile(delegate { File.Delete(paths.App); });
        File.Delete(paths.App + ".pending");
        File.Delete(paths.Uninstaller + ".pending");
        RequireOrdinaryFolder(paths.ShortcutFolder);
        File.Delete(paths.Shortcut);
        RemoveEmpty(paths.ShortcutFolder);
        Registry.CurrentUser.DeleteSubKeyTree(paths.RegistryKey, false);
        RetryFile(delegate { File.Delete(paths.Uninstaller); });
        File.Delete(paths.Ownership);
        RemoveEmpty(paths.Root);
    }

    static bool StartsAtLogin(InstallPaths paths)
    {
#if TEST_PATHS
        return false;
#else
        LoginStartupMode mode;
        try { mode = LoginStartup.Read(paths.App); }
        catch (Exception ex)
        {
            if (!LoginStartup.IsUnavailable(ex)) throw;
            mode = LoginStartup.ReadLegacy(paths.App);
        }
        return mode == LoginStartupMode.Scheduled || mode == LoginStartupMode.Legacy;
#endif
    }

    static void SetStartup(InstallPaths paths, bool enabled)
    {
#if !TEST_PATHS
        LoginStartup.Set(paths.App, enabled);
#endif
    }

    static void MigrateStartup(InstallPaths paths)
    {
#if !TEST_PATHS
        try { LoginStartup.Migrate(paths.App); }
        catch (Exception ex)
        {
            // Keep the previous entry when Task Scheduler cannot register the replacement.
            if (!LoginStartup.IsUnavailable(ex)) throw;
        }
#endif
    }

    static void RetryFile(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (IOException) { if (attempt == 20) throw; }
            catch (UnauthorizedAccessException) { if (attempt == 20) throw; }
            Thread.Sleep(150);
        }
    }

    static void RemoveEmpty(string folder)
    {
        if (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length == 0) Directory.Delete(folder);
    }

    static string Quote(string path) { return "\"" + path + "\""; }

#if UNINSTALL
    static void StartWorker(bool quiet)
    {
        string copy = Path.Combine(Path.GetTempPath(), "OrbitUninstall-" + Guid.NewGuid().ToString("N") + ".exe");
        File.Copy(Application.ExecutablePath, copy);
        try
        {
            using (Process worker = Process.Start(new ProcessStartInfo(copy,
                "--worker " + Process.GetCurrentProcess().Id + (quiet ? " --quiet" : "")) { UseShellExecute = false }))
            {
                if (worker == null) throw new IOException("Не удалось запустить удаление.");
            }
        }
        catch { File.Delete(copy); throw; }
    }

    static void WaitForParent(int pid)
    {
        try
        {
            using (var parent = Process.GetProcessById(pid))
                if (!parent.WaitForExit(8000)) throw new IOException("Не удалось закрыть окно удаления.");
        }
        catch (ArgumentException) { }
    }

    static void CleanWorker()
    {
        // The worker is an executable image and can only be deleted once it exits.
        string worker = Application.ExecutablePath;
        if (!string.Equals(Path.GetDirectoryName(worker).TrimEnd('\\'), Path.GetTempPath().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(worker).StartsWith("OrbitUninstall-", StringComparison.Ordinal)) return;
        const string script = "$owner = Get-Process -Id ([int]$env:ORBIT_WORKER_PID) -ErrorAction SilentlyContinue\n"
            + "if ($owner) { $owner.WaitForExit() }\n"
            + "Remove-Item -LiteralPath $env:ORBIT_WORKER_FILE -Force -ErrorAction SilentlyContinue";
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        command.CreateNoWindow = true;
        command.UseShellExecute = false;
        command.EnvironmentVariables["ORBIT_WORKER_PID"] = Process.GetCurrentProcess().Id.ToString();
        command.EnvironmentVariables["ORBIT_WORKER_FILE"] = worker;
        try { using (Process.Start(command)) { } }
        catch (System.ComponentModel.Win32Exception) { }
    }
#else
    sealed class InstallWindow : Form
    {
        internal InstallWindow(InstallPaths paths)
        {
            bool updating = paths.IsInstalled;
            Text = updating ? "Обновление Orbit" : "Установка Orbit";
            Font = new Font("Segoe UI", 10F);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(484, 246);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.FromArgb(22, 26, 43);
            ForeColor = Color.FromArgb(244, 246, 255);

            var title = new Label
            {
                Text = Text, Font = new Font("Segoe UI", 21F, FontStyle.Bold),
                Location = new Point(24, 21), Size = new Size(432, 45)
            };
            var description = new Label
            {
                Text = updating ? "Новая версия будет установлена поверх текущей. Закрепления и настройки сохранятся."
                    : "Orbit будет установлен для текущего пользователя. Ярлык появится в меню «Пуск».",
                Location = new Point(25, 82), Size = new Size(427, 54),
                ForeColor = Color.FromArgb(187, 198, 222)
            };
            var progress = new ProgressBar
            {
                Location = new Point(25, 146), Size = new Size(430, 8),
                Style = ProgressBarStyle.Marquee, Visible = false
            };
            bool startsAtLogin = updating && StartsAtLogin(paths);
            var startup = new CheckBox { Text = "Запускать при входе в Windows", Checked = startsAtLogin,
                AutoSize = true, Location = new Point(26, 168) };
            var launch = new CheckBox { Text = "Запустить Orbit", Checked = true, AutoSize = true, Location = new Point(26, 197) };
            var install = new Button
            {
                Text = updating ? "Обновить" : "Установить",
                Location = new Point(315, 180), Size = new Size(140, 43),
                FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(184, 244, 214),
                ForeColor = Color.FromArgb(22, 32, 36)
            };
            install.FlatAppearance.BorderSize = 0;
            Controls.AddRange(new Control[] { title, description, progress, startup, launch, install });
            AcceptButton = install;
            bool busy = false;
            FormClosing += (sender, e) => { if (busy) e.Cancel = true; };
            install.Click += async (sender, e) =>
            {
                install.Enabled = false;
                launch.Enabled = false;
                startup.Enabled = false;
                bool enableStartup = startup.Checked;
                progress.Visible = true;
                busy = true;
                string failure = null;
                try
                {
                    await Task.Run(delegate
                    {
                        Maintain(delegate
                        {
                            Install(paths);
                            if (enableStartup != startsAtLogin) SetStartup(paths, enableStartup);
                            else if (updating) MigrateStartup(paths);
                        });
                    });
                }
                catch (Exception ex) { failure = ex.Message; }
                busy = false;
                progress.Visible = false;
                if (failure != null)
                {
                    MessageBox.Show(this, failure, "Orbit", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    launch.Enabled = true;
                    startup.Enabled = true;
                    install.Enabled = true;
                    return;
                }
                if (launch.Checked)
                {
                    try { using (Process.Start(new ProcessStartInfo(paths.App) { UseShellExecute = true })) { } }
                    catch (System.ComponentModel.Win32Exception) { MessageBox.Show(this, "Orbit установлен. Его можно открыть из меню «Пуск»."); }
                }
                Close();
            };
        }
    }
#endif
}
