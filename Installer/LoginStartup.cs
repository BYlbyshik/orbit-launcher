using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32;

namespace Orbit
{
    internal enum LoginStartupMode { Off, Scheduled, Legacy, Paused }

    internal static class LoginStartup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        const string Entry = "OrbitLauncher";
        const string Description = "Starts Orbit Launcher in the current user's desktop session.";
        internal const string LoginArgument = "--login";
        const int TaskCreateOrUpdate = 6;
        const int LogonInteractiveToken = 3;
        const int TriggerLogon = 9;
        const int ActionExecute = 0;
        const int RunLevelLeastPrivilege = 0;
        const int IgnoreNewInstance = 2;

        static string UserId()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var sid = identity.User;
                if (sid == null) throw new InvalidOperationException("Windows user SID unavailable.");
                return sid.Value;
            }
        }

        static string TaskName(string userId) { return "Orbit Launcher - " + userId; }

        static dynamic Connect()
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) throw new InvalidOperationException("Task Scheduler unavailable.");
            var instance = Activator.CreateInstance(type);
            if (instance == null) throw new InvalidOperationException("Task Scheduler unavailable.");
            dynamic scheduler = instance;
            scheduler.Connect();
            return scheduler;
        }

#if NET8_0_OR_GREATER
#pragma warning disable 8603 // A missing task returns null in both the installer and the application.
#endif
        static dynamic FindTask(dynamic folder, string name, string appPath)
        {
            dynamic task;
            try { task = folder.GetTask(name); }
            catch (FileNotFoundException) { return null; }
            catch (COMException ex)
            {
                if (ex.HResult == unchecked((int)0x80070002)) return null;
                throw;
            }

            dynamic definition = task.Definition;
            if ((string)definition.RegistrationInfo.Description != Description || (int)definition.Actions.Count != 1
                || (int)definition.Actions.Item(1).Type != ActionExecute
                || !string.Equals((string)definition.Actions.Item(1).Path, appPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The startup task name is already in use.");
            return task;
        }

#if NET8_0_OR_GREATER
#pragma warning restore 8603
#endif

        static dynamic CreateDefinition(dynamic scheduler, string appPath, string userId)
        {
            dynamic definition = scheduler.NewTask(0);
            definition.RegistrationInfo.Description = Description;
            definition.Principal.UserId = userId;
            definition.Principal.LogonType = LogonInteractiveToken;
            definition.Principal.RunLevel = RunLevelLeastPrivilege;

            dynamic trigger = definition.Triggers.Create(TriggerLogon);
            trigger.UserId = userId;

            dynamic options = definition.Settings;
            options.MultipleInstances = IgnoreNewInstance;
            options.ExecutionTimeLimit = "PT0S";
            options.DisallowStartIfOnBatteries = false;
            options.StopIfGoingOnBatteries = false;
            options.RestartInterval = "PT1M";
            options.RestartCount = 3;

            dynamic action = definition.Actions.Create(ActionExecute);
            action.Path = appPath;
            action.Arguments = LoginArgument;
            action.WorkingDirectory = Path.GetDirectoryName(appPath);
            return definition;
        }

        internal static LoginStartupMode Read(string appPath)
        {
            string user = UserId();
            dynamic scheduler = Connect();
            dynamic task = FindTask(scheduler.GetFolder(@"\"), TaskName(user), appPath);
            if (task != null)
                return (bool)task.Enabled ? LoginStartupMode.Scheduled : LoginStartupMode.Paused;
            return ReadLegacy(appPath);
        }

        internal static LoginStartupMode ReadLegacy(string appPath)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                if (key == null || !MatchesLegacy(key.GetValue(Entry) as string ?? "", appPath)) return LoginStartupMode.Off;

            using (var key = Registry.CurrentUser.OpenSubKey(ApprovalKey))
            {
                var approval = key == null ? null : key.GetValue(Entry);
                return approval == null || LegacyAllowed(approval) ? LoginStartupMode.Legacy : LoginStartupMode.Paused;
            }
        }

        static bool LegacyAllowed(object approval)
        {
            if (approval == null) return true;
            var bytes = approval as byte[];
            return bytes != null && bytes.Length > 0 && bytes[0] == 2;
        }

        static bool MatchesLegacy(string command, string appPath)
        {
            return string.Equals(command, "\"" + appPath + "\"", StringComparison.OrdinalIgnoreCase);
        }

        static void RemoveLegacy(string appPath)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (key != null && MatchesLegacy(key.GetValue(Entry) as string ?? "", appPath)) key.DeleteValue(Entry, false);
        }

        internal static void Migrate(string appPath)
        {
            if (ReadLegacy(appPath) != LoginStartupMode.Legacy) return;
            string user = UserId();
            string name = TaskName(user);
            dynamic scheduler = Connect();
            dynamic folder = scheduler.GetFolder(@"\");
            dynamic task = FindTask(folder, name, appPath);
            if (task != null)
            {
                if ((bool)task.Enabled) RemoveLegacy(appPath);
                return;
            }
            Enable(scheduler, folder, name, appPath, user, false);
        }

        internal static void Set(string appPath, bool enabled)
        {
            string user = UserId();
            string name = TaskName(user);
            dynamic scheduler = Connect();
            dynamic folder = scheduler.GetFolder(@"\");
            dynamic task = FindTask(folder, name, appPath);
            if (enabled)
            {
                Enable(scheduler, folder, name, appPath, user, task != null);
                return;
            }

            if (task != null) task.Enabled = false;
            RemoveLegacy(appPath);
            if (task != null) folder.DeleteTask(name, 0);
        }

        static void Enable(dynamic scheduler, dynamic folder, string name, string appPath, string user, bool existed)
        {
            dynamic definition = CreateDefinition(scheduler, appPath, user);
            folder.RegisterTaskDefinition(name, definition, TaskCreateOrUpdate, user, null, LogonInteractiveToken, null);
            try { RemoveLegacy(appPath); }
            catch
            {
                if (!existed) folder.DeleteTask(name, 0);
                throw;
            }
        }

        internal static bool IsUnavailable(Exception error)
        {
            return error is COMException || error is IOException || error is UnauthorizedAccessException
                || error is SecurityException || error is InvalidOperationException || error is RuntimeBinderException;
        }

     }
}
