using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Orbit;

static partial class Setup
{
    const string AppMutex = @"Local\OrbitLauncher";
    const string StopEvent = @"Local\OrbitLauncher.Shutdown";
    const string UninstallExe = "OrbitUninstall.exe";
    const string AppExe = "Orbit.exe";
    const string ComponentFile = "Orbit.components";
    const string Launcher = "Orbit Launcher";
    const string Messenger = "Orbit Messenger";
    static readonly string[] Entries = { Launcher, Messenger };
    static readonly string[] Links = { Launcher, Messenger, "Orbit" };
    const string Marker = "orbit-install.txt";
    const string Identity = "Orbit Launcher for Windows";
    const string RealKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OrbitLauncher";

    sealed class InstallPaths
    {
        public readonly string Root;
        public readonly string DefaultRoot;
        public readonly string ShortcutFolder;
        public readonly string DesktopFolder;
        public readonly string RegistryKey;
        public readonly string MutexName;
        public readonly string ShutdownEvent;
#if TEST_PATHS
        readonly string testRoot;
#endif

        public InstallPaths()
        {
#if TEST_PATHS
            Guid id;
            if (!Guid.TryParse(Environment.GetEnvironmentVariable("ORBIT_SETUP_TEST_ID"), out id))
                throw new InvalidOperationException("Set ORBIT_SETUP_TEST_ID for an isolated test.");
            testRoot = Path.Combine(Path.GetTempPath(), "OrbitSetupTests", id.ToString("N"));
            DefaultRoot = Path.Combine(testRoot, "Orbit");
            ShortcutFolder = Path.Combine(testRoot, "Programs");
            DesktopFolder = Path.Combine(testRoot, "Desktop");
            RegistryKey = @"Software\OrbitSetupTests\" + id.ToString("N");
            MutexName = AppMutex + "." + id.ToString("N");
            ShutdownEvent = StopEvent + "." + id.ToString("N");
#else
            DefaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Orbit");
            ShortcutFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Orbit Launcher");
            DesktopFolder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            RegistryKey = RealKey;
            MutexName = AppMutex;
            ShutdownEvent = StopEvent;
#endif
            using (var registration = Registry.CurrentUser.OpenSubKey(RegistryKey))
            {
                string savedPath = registration == null ? null : registration.GetValue("InstallLocation") as string;
                Root = ExistingRoot(savedPath) ?? DefaultRoot;
            }
        }

        InstallPaths(InstallPaths current, string root)
        {
            Root = current.Normalize(root);
            DefaultRoot = current.DefaultRoot;
            ShortcutFolder = current.ShortcutFolder;
            DesktopFolder = current.DesktopFolder;
            RegistryKey = current.RegistryKey;
            MutexName = current.MutexName;
            ShutdownEvent = current.ShutdownEvent;
#if TEST_PATHS
            testRoot = current.testRoot;
#endif
        }

        public InstallPaths At(string root) { return new InstallPaths(this, root); }

        string ExistingRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return null;
            try
            {
                string path = Normalize(root);
                return Owns(path) ? path : null;
            }
            catch (Exception ex)
            {
                if (!IsPathError(ex)) throw;
                return null;
            }
        }

        string Normalize(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("Укажите папку установки.");
            string typed = Environment.ExpandEnvironmentVariables(root.Trim());
            if (typed.Length < 3 || !char.IsLetter(typed[0]) || typed[1] != ':' ||
                (typed[2] != '\\' && typed[2] != '/'))
                throw new InvalidOperationException("Укажите полный путь к папке на локальном диске.");
            string full = Path.GetFullPath(typed);
            if (full.TrimEnd('\\').Length <= Path.GetPathRoot(full).TrimEnd('\\').Length)
                throw new InvalidOperationException("Выберите отдельную папку, а не корень диска.");
            full = full.TrimEnd('\\');
            string settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrbitLauncher");
            if (full.Equals(settings, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Выберите папку программы отдельно от папки настроек Orbit.");
#if TEST_PATHS
            if (!full.StartsWith(testRoot.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected directory is outside the isolated setup test.");
#endif
            return full;
        }

        public string CoordinatorFolder
        {
            get
            {
#if TEST_PATHS
                return Path.Combine(testRoot, "OrbitLauncher");
#else
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(local)) throw new IOException("Папка настроек Orbit недоступна.");
                return Path.Combine(local, "OrbitLauncher");
#endif
            }
        }

        public string App { get { return Path.Combine(Root, AppExe); } }
        public string Components { get { return Path.Combine(Root, ComponentFile); } }
        public string Uninstaller { get { return Path.Combine(Root, UninstallExe); } }
        public string Entry(string edition) { return Path.Combine(Root, edition + ".exe"); }
        public string Ownership { get { return Path.Combine(Root, Marker); } }
        public bool IsInstalled { get { return Owns(Root); } }

        static bool Owns(string root)
        {
            if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
            string marker = Path.Combine(root, Marker);
            return File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0 &&
                new FileInfo(marker).Length <= 256 && File.ReadAllText(marker) == Identity;
        }
    }

    // The launcher, Start menu shortcut and login task share this one selection.
    // Updating an older installation without a component file keeps all features.
    static string EditionName(string selection)
    {
        return selection == "transport" ? Messenger : selection == "orbit" ? Launcher : "Orbit Complete";
    }

    static bool Includes(string selection, string edition)
    {
        return selection == "all" || edition == EditionName(selection);
    }

    // Bulba can preselect one of the three editions, never bypass confirmation
    // or change the feature set of a background update.
    static string ChooseEdition(string[] args)
    {
        int position = Array.IndexOf(args, "--edition");
        if (position < 0) return null;
        if (position + 1 >= args.Length || position != Array.LastIndexOf(args, "--edition") ||
            Array.IndexOf(args, "--quiet") >= 0 || Array.IndexOf(args, "--update") >= 0 ||
            Array.IndexOf(args, "--components") >= 0)
            throw new InvalidOperationException("Редакцию Orbit можно выбрать только при установке с подтверждением.");
        switch (args[position + 1])
        {
            case "launcher": return "orbit";
            case "messenger": return "transport";
            case "complete": return "all";
            default: throw new InvalidOperationException("Выберите Orbit Launcher, Messenger или Complete.");
        }
    }

    static bool IsSelection(string value)
    {
        return value == "all" || value == "orbit" || value == "transport";
    }

    static string ReadSelection(InstallPaths paths)
    {
        if (!paths.IsInstalled) return "all";
        FileAttributes flags;
        try { flags = File.GetAttributes(paths.Components); }
        catch (FileNotFoundException) { return "all"; }
        if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Файл выбора компонентов недоступен. Проверьте Orbit.components в папке установки.");
        if (new FileInfo(paths.Components).Length <= 64)
        {
            string value = File.ReadAllText(paths.Components).Trim();
            if (IsSelection(value)) return value;
        }
        throw new InvalidDataException("Выберите компоненты заново в установщике Orbit.");
    }

    static void SaveSelection(InstallPaths paths, string value)
    {
        if (!IsSelection(value)) throw new InvalidOperationException("Неизвестный набор компонентов.");
        SaveText(paths.Components, value);
    }

    // Only the first interactive Messenger/Complete install can offer a
    // coordinator. No network request or implicit consent to connect here.
    static bool TryCoordinator(string input, out string origin)
    {
        origin = null;
        string raw = input.Trim();
        if (raw.Length == 0) return true;
        if (raw.Length > 2048) return false;
        var match = System.Text.RegularExpressions.Regex.Match(raw,
            @"^(?:(https?)://)?(\[[0-9a-f:.]+\]|[^:/\\?#@%\s]+)(?::([0-9]{1,5}))?/?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success) return false;
        string scheme = match.Groups[1].Success ? match.Groups[1].Value.ToLowerInvariant() : "https";
        string host = match.Groups[2].Value;
        if (scheme == "http" && host != "127.0.0.1" && host != "[::1]") return false;
        string port = match.Groups[3].Success ? ":" + match.Groups[3].Value : "";
        Uri address;
        if (!Uri.TryCreate(scheme + "://" + host + port, UriKind.Absolute, out address) ||
            address.Port < 1 || address.HostNameType == UriHostNameType.Basic ||
            (address.HostNameType == UriHostNameType.IPv4 && address.Host != host)) return false;
        if (address.HostNameType == UriHostNameType.Dns)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(host, @"^[0-9.]+$")) return false;
            try { host = new System.Globalization.IdnMapping { UseStd3AsciiRules = true }.GetAscii(host); }
            catch (ArgumentException) { return false; }
            if (!Uri.TryCreate(scheme + "://" + host + port, UriKind.Absolute, out address) ||
                address.HostNameType != UriHostNameType.Dns) return false;
        }
        // .NET Framework can expand [::1], losing the literal accepted by the client.
        origin = address.HostNameType == UriHostNameType.IPv6
            ? scheme + "://" + host + port : address.GetLeftPart(UriPartial.Authority);
        return true;
    }

    static void SaveCoordinator(InstallPaths paths, string origin)
    {
        string directory = paths.CoordinatorFolder;
        if ((Directory.CreateDirectory(directory).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка настроек Orbit является перенаправлением.");
        SaveText(Path.Combine(directory, "CoordinatorSetup.txt"), origin);
    }

    static void SaveText(string destination, string value)
    {
        var staging = destination + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(value);
            CommitFile(staging, destination);
        }
        finally { File.Delete(staging); }
    }

    sealed class SetupProgress
    {
        public readonly int Percent;
        public readonly string Caption;
        public SetupProgress(int percent, string caption) { Percent = percent; Caption = caption; }
    }

    static void Progress(IProgress<SetupProgress> progress, int percent, string caption)
    {
        if (progress != null) progress.Report(new SetupProgress(percent, caption));
    }

    static bool IsPathError(Exception ex)
    {
        return ex is IOException || ex is ArgumentException || ex is InvalidOperationException ||
            ex is NotSupportedException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException;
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
#if !UNINSTALL
            string edition = ChooseEdition(args);
#endif
#if TEST_PATHS && !UNINSTALL
            int target = Array.IndexOf(args, "--target");
            if (target >= 0)
            {
                if (target + 1 >= args.Length || paths.IsInstalled)
                    throw new InvalidOperationException("The isolated target can only be chosen for a new installation.");
                paths = paths.At(args[target + 1]);
            }
            int preview = Array.IndexOf(args, "--preview");
            if (preview >= 0 && preview + 1 < args.Length)
            {
                using (var window = new SetupWindow(paths, Array.IndexOf(args, "--preview-removal") >= 0, edition))
                    window.SavePreview(args[preview + 1]);
                return 0;
            }
            int fixture = Array.IndexOf(args, "--test-select");
            if (fixture >= 0)
            {
                using (var window = new SetupWindow(paths, false, edition))
                    return window.TestSelection(args[fixture+1], args[fixture+2]);
            }
#endif
#if UNINSTALL
            int pid;
            if (args.Length >= 2 && args[0] == "--worker" && int.TryParse(args[1], out pid))
            {
                try
                {
                    WaitForParent(pid);
                    if (quiet) Maintain(paths, delegate { Remove(paths, null); });
                    else
                    {
                        using (var window = new SetupWindow(paths, true)) Application.Run(window);
                    }
                }
                finally { CleanWorker(); }
            }
            else
            {
                if (!paths.IsInstalled) throw new InvalidOperationException("Установка Orbit не найдена.");
                StartWorker(quiet);
            }
#else
            bool update = Array.IndexOf(args, "--update") >= 0;
            bool startAtLogin = Array.IndexOf(args, "--autostart") >= 0;
            // Keep routine, unattended updates offline unless the caller opts in.
            bool withWebView = (quiet || update) && Array.IndexOf(args, "--with-webview2") >= 0;
            bool desktopShortcut = Array.IndexOf(args, "--desktop-shortcut") >= 0;
            int componentIndex = Array.IndexOf(args, "--components");
            string selection = null;
            if (componentIndex >= 0)
            {
                if (update || !quiet || componentIndex + 1 >= args.Length || !IsSelection(args[componentIndex + 1]))
                    throw new InvalidOperationException("Для тихой установки укажите --quiet --components all, orbit или transport.");
                selection = args[componentIndex + 1];
            }
            Action install = delegate
            {
                string selected = selection ?? ReadSelection(paths);
                bool keepDesktop = desktopShortcut || OwnDesktopShortcut(paths);
                if (keepDesktop) ValidateDesktopShortcut(paths, selected);
                Install(paths, null, selected);
                if (startAtLogin) SetStartup(paths, true);
                else MigrateStartup(paths);
                if (keepDesktop) SetDesktopShortcut(paths, true);
            };
            if (update)
            {
                if (!paths.IsInstalled) throw new InvalidOperationException("Установленная версия Orbit не найдена.");
                Maintain(paths, install);
                string warning = withWebView ? InstallWebView() : "";
                LaunchOrbit(paths);
                if (warning.Length > 0) return 2;
            }
            else if (quiet)
            {
                Maintain(paths, install);
                if (withWebView && InstallWebView().Length > 0) return 2;
            }
            else
            {
                using (var window = new SetupWindow(paths, false, edition)) Application.Run(window);
            }
#endif
            return 0;
        }
        catch (Exception ex)
        {
            if (!quiet) MessageBox.Show(ex.Message, "Orbit", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    static void Maintain(InstallPaths paths, Action action)
    {
        using (var app = new Mutex(false, paths.MutexName))
        {
            bool owned = Claim(app, 0);
            try
            {
                if (!owned)
                {
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        EventWaitHandle exit;
                        if (EventWaitHandle.TryOpenExisting(paths.ShutdownEvent, out exit))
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

    static void ValidateTarget(InstallPaths paths)
    {
        RequireOrdinaryFolder(paths.Root);
        if (File.Exists(paths.Root)) throw new IOException("По этому пути уже находится файл.");
        if (Directory.Exists(paths.Root) && !paths.IsInstalled && Directory.GetFileSystemEntries(paths.Root).Length != 0)
            throw new IOException("В папке уже есть файлы. Выберите пустую папку или укажите новую.");
    }

    static void Install(InstallPaths paths, IProgress<SetupProgress> progress, string selection)
    {
        Progress(progress, 10, "Проверяем папку установки");
        ValidateTarget(paths);
        RequireOrdinaryFolder(paths.ShortcutFolder);
        ValidateLinks(paths, paths.ShortcutFolder, selection);
        foreach (var edition in Entries)
            if (Includes(selection, edition) && File.Exists(paths.Entry(edition)) && !OwnEntry(paths, edition))
                throw new IOException("В папке уже есть другой файл " + edition + ".exe.");
        Directory.CreateDirectory(paths.Root);
        if (!paths.IsInstalled) File.WriteAllText(paths.Ownership, Identity);

        // A fresh binary defaults to all features. Commit its choice first.
        // Existing choices are kept until both new executables are in place.
        bool newApp = !File.Exists(paths.App);
        if (newApp) SaveSelection(paths, selection);
        Extract(AppExe, paths.App, progress, 16, 75, "Копируем файлы Orbit");
        Extract(UninstallExe, paths.Uninstaller, progress, 75, 82, "Устанавливаем деинсталлятор");
        foreach (var edition in Entries)
            if (Includes(selection, edition))
            {
                string resource = edition + ".exe";
                Extract(resource, paths.Entry(edition), null, 0, 0, null);
            }
        if (!newApp) SaveSelection(paths, selection);
        Progress(progress, 85, "Создаём ярлыки в меню «Пуск»");
        SyncLinks(paths, paths.ShortcutFolder, selection);
        foreach (var edition in Entries)
            if (!Includes(selection, edition)) RemoveEntry(paths, edition);
        Progress(progress, 91, "Регистрируем Orbit в Windows");
        using (var key = Registry.CurrentUser.CreateSubKey(paths.RegistryKey))
        {
            key.SetValue("DisplayName", EditionName(selection));
            key.SetValue("DisplayVersion", FileVersionInfo.GetVersionInfo(paths.App).ProductVersion ?? "1.0");
            key.SetValue("DisplayIcon", Quote(paths.Entry(selection == "transport" ? Messenger : Launcher)) + ",0");
            key.SetValue("Publisher", "Orbit");
            key.SetValue("InstallLocation", paths.Root);
            key.SetValue("UninstallString", Quote(paths.Uninstaller));
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)((new FileInfo(paths.App).Length + new FileInfo(paths.Uninstaller).Length + 1023) / 1024),
                RegistryValueKind.DWord);
        }
    }

    static void Extract(string resource, string destination, IProgress<SetupProgress> progress, int start, int end, string caption)
    {
        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".pending";
        Progress(progress, start, caption);
        try
        {
            using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            {
                if (from == null) throw new InvalidDataException("Установочный файл повреждён.");
                using (var to = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (progress == null) from.CopyTo(to);
                    else
                    {
                        byte[] buffer = new byte[128 * 1024];
                        long copied = 0;
                        int lastPercent = start;
                        for (int count; (count = from.Read(buffer, 0, buffer.Length)) != 0; )
                        {
                            to.Write(buffer, 0, count);
                            copied += count;
                            int percent = start + (int)(copied * (end - start) / Math.Max(1L, from.Length));
                            if (percent == lastPercent) continue;
                            lastPercent = percent;
                            Progress(progress, percent, caption);
                        }
                    }
                }
            }

            CommitFile(staging, destination);
        }
        finally { File.Delete(staging); }
    }

    static void CommitFile(string staging, string destination)
    {
        RetryFile(delegate
        {
            if (File.Exists(destination))
            {
                if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Файл Orbit является перенаправлением.");
                File.Replace(staging, destination, null);
            }
            else File.Move(staging, destination);
        });
    }

    static bool OwnEntry(InstallPaths paths, string edition)
    {
        string entry = paths.Entry(edition);
        return File.Exists(entry) && (File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0 &&
            FileVersionInfo.GetVersionInfo(entry).ProductName == "Orbit Windows Entry";
    }

    static void RemoveEntry(InstallPaths paths, string edition)
    {
        if (OwnEntry(paths, edition))
            RetryFile(delegate { File.Delete(paths.Entry(edition)); });
    }

    static string Shortcut(string folder, string edition)
    {
        return Path.Combine(folder, edition + ".lnk");
    }

    static bool OwnLink(InstallPaths paths, string folder, string edition)
    {
        string file = Shortcut(folder, edition);
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic shortcut = shell.CreateShortcut(file);
            return string.Equals((string)shortcut.TargetPath, paths.Entry(edition), StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrEmpty((string)shortcut.Arguments);
        }
        catch (Exception ex)
        {
            if (!(ex is System.Runtime.InteropServices.COMException) && !IsPathError(ex)) throw;
            return false;
        }
    }

    static void ValidateLinks(InstallPaths paths, string folder, string selection)
    {
        foreach (string name in Entries)
            if (Includes(selection, name) && File.Exists(Shortcut(folder, name)) && !OwnLink(paths, folder, name))
                throw new InvalidOperationException("Ярлык «" + name + "» уже занят. Переименуйте его или отключите создание ярлыка.");
    }

    static void SyncLinks(InstallPaths paths, string folder, string selection)
    {
        if (selection != null)
        {
            ValidateLinks(paths, folder, selection);
            Directory.CreateDirectory(folder);
            foreach (string name in Entries)
            {
                if (!Includes(selection, name)) continue;
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                dynamic shortcut = shell.CreateShortcut(Shortcut(folder, name));
                shortcut.TargetPath = paths.Entry(name);
                shortcut.IconLocation = paths.Entry(name) + ",0";
                shortcut.Arguments = "";
                shortcut.WorkingDirectory = paths.Root;
                shortcut.Description = name;
                shortcut.Save();
            }
        }
        foreach (string name in Links)
            if ((name == "Orbit" || selection == null || !Includes(selection, name)) && OwnLink(paths, folder, name))
                File.Delete(Shortcut(folder, name));
    }

    static bool OwnDesktopShortcut(InstallPaths paths)
    {
        if (!string.IsNullOrEmpty(paths.DesktopFolder))
            foreach (string name in Links)
                if (OwnLink(paths, paths.DesktopFolder, name)) return true;
        return false;
    }

    static void SetDesktopShortcut(InstallPaths paths, bool enabled)
    {
        if (!string.IsNullOrEmpty(paths.DesktopFolder))
            SyncLinks(paths, paths.DesktopFolder, enabled ? ReadSelection(paths) : null);
    }

    static void ValidateDesktopShortcut(InstallPaths paths, string selection)
    {
        if (!string.IsNullOrEmpty(paths.DesktopFolder)) ValidateLinks(paths, paths.DesktopFolder, selection);
    }

    static void Remove(InstallPaths paths, IProgress<SetupProgress> progress)
    {
        RequireOrdinaryFolder(paths.Root);
        if (!paths.IsInstalled) throw new InvalidOperationException("Установка Orbit не найдена.");
        Progress(progress, 16, "Отключаем автозапуск");
        SetStartup(paths, false);
        Progress(progress, 38, "Удаляем файлы Orbit");
        RetryFile(delegate { File.Delete(paths.App); });
        File.Delete(paths.App + ".pending");
        File.Delete(paths.Uninstaller + ".pending");
        Progress(progress, 70, "Убираем ярлыки Orbit");
        RequireOrdinaryFolder(paths.ShortcutFolder);
        SyncLinks(paths, paths.ShortcutFolder, null);
        foreach (string name in Entries) RemoveEntry(paths, name);
        RemoveEmpty(paths.ShortcutFolder);
        SetDesktopShortcut(paths, false);
        Progress(progress, 86, "Завершаем удаление");
        RetryFile(delegate { File.Delete(paths.Uninstaller); });
        File.Delete(paths.Components);
        File.Delete(paths.Ownership);
        Registry.CurrentUser.DeleteSubKeyTree(paths.RegistryKey, false);
        RemoveEmpty(paths.Root);
    }

    static void LaunchOrbit(InstallPaths paths)
    {
#if TEST_PATHS
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(paths.DefaultRoot), "launch.txt"), paths.App);
#else
        using (Process.Start(new ProcessStartInfo(paths.App) { UseShellExecute = true, WorkingDirectory = paths.Root })) { }
#endif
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
#endif
}
