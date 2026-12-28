// Separate Windows entry points share one local Orbit engine and profile. Never
// forward user-controlled arguments or resolve an executable via PATH.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyProduct("Orbit Windows Entry")]
[assembly: System.Reflection.AssemblyCompany("Orbit")]
#if MESSENGER
[assembly: System.Reflection.AssemblyTitle("Orbit Messenger")]
#else
[assembly: System.Reflection.AssemblyTitle("Orbit Launcher")]
#endif

static class EditionEntry
{
#if MESSENGER
    const string Title = "Orbit Messenger";
    const string Command = "--messenger";
#else
    const string Title = "Orbit Launcher";
    const string Command = "--launcher";
#endif

    [STAThread]
    static int Main()
    {
        try
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string engine = Path.Combine(root, "Orbit.exe");
            if ((File.GetAttributes(engine) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Недоступен файл Orbit.exe.");
            using (Process.Start(new ProcessStartInfo(engine, Command) { WorkingDirectory = root, UseShellExecute = false })) { }
            return 0;
        }
        catch (Exception ex)
        {
            if (!(ex is IOException || ex is Win32Exception || ex is UnauthorizedAccessException)) throw;
            MessageBox.Show("Не удалось запустить " + Title + ". Запустите установщик Orbit ещё раз.\n\n" + ex.Message,
                Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
