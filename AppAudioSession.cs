using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Orbit;

sealed record AppAudioKey(string Instance, uint ProcessId, long Started);
sealed record AppAudioLevel(AppAudioKey Key, int Percent, bool Muted);

interface IAppAudioSession
{
    AppAudioLevel? Read();
    AppAudioLevel? Change(AppAudioKey key, int? percent, bool? mute);
}

// This adapter only opens Windows render sessions for the exact player executable.
// COM references stay on the worker thread and are never cached across device changes.
sealed class AppAudioSession(Func<string?> executable) : IAppAudioSession
{
    static readonly Guid ManagerId = typeof(IAudioSessionManager2).GUID;
    string? playerPath;

    public AppAudioLevel? Read() => Visit(null, null, null);

    public AppAudioLevel? Change(AppAudioKey key, int? percent, bool? mute)
    {
        if (percent is < 0 or > 100 || percent is null && mute is null) return null;
        return Visit(key, percent, mute);
    }

    AppAudioLevel? Visit(AppAudioKey? expected, int? percent, bool? mute)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? devices = null;
        try
        {
            if (playerPath is null || !File.Exists(playerPath)) playerPath = executable();
            if (string.IsNullOrEmpty(playerPath) || !Path.IsPathFullyQualified(playerPath)) return null;
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            enumerator.EnumAudioEndpoints(0, 1, out devices); // eRender, DEVICE_STATE_ACTIVE
            devices.GetCount(out uint count);
            AppAudioLevel? idle = null;
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                IAudioSessionManager2? manager = null;
                IAudioSessionEnumerator? sessions = null;
                try
                {
                    devices.Item(i, out device);
                    device.Activate(in ManagerId, 23, 0, out manager);
                    manager.GetSessionEnumerator(out sessions);
                    sessions.GetCount(out int length);
                    for (int j = 0; j < length; j++)
                    {
                        object? session = null;
                        try
                        {
                            sessions.GetSession(j, out session);
                            if (session is not IAudioSessionControl2 control || session is not ISimpleAudioVolume volume)
                                continue;
                            control.GetState(out int state);
                            // GetProcessId can succeed with a nonzero result for a shared session.
                            if (state is not (0 or 1) || control.IsSystemSoundsSession() != 1 ||
                                control.GetProcessId(out uint pid) != 0 || pid == 0 ||
                                expected is not null && pid != expected.ProcessId) continue;
                            long started = RunningApps.MatchingProcessStart(pid, playerPath);
                            if (started <= 0) continue;
                            control.GetSessionInstanceIdentifier(out string instance);
                            if (string.IsNullOrEmpty(instance)) continue;
                            var key = new AppAudioKey(instance, pid, started);
                            if (expected is not null)
                            {
                                if (expected != key) continue;
                                if (percent is int level) volume.SetMasterVolume(level / 100f, 0);
                                if (mute is bool muted) volume.SetMute(muted, 0);
                            }
                            volume.GetMasterVolume(out float scalar);
                            volume.GetMute(out bool isMuted);
                            if (!float.IsFinite(scalar)) continue;
                            var result = new AppAudioLevel(key, (int)Math.Round(Math.Clamp(scalar, 0, 1) * 100), isMuted);
                            if (state == 1 || expected is not null) return result;
                            idle ??= result;
                        }
                        catch (COMException) { /* A session may disappear during enumeration. */ }
                        finally { Release(session); }
                    }
                }
                catch (COMException) { /* Continue with the remaining render devices. */ }
                finally { Release(sessions); Release(manager); Release(device); }
            }
            return idle;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidCastException or
            InvalidOperationException or UnauthorizedAccessException or
            IOException or System.Security.SecurityException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally { Release(devices); Release(enumerator); }
    }

    static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint mask, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(in Guid id, uint context, nint parameters, out IAudioSessionManager2 result);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl(nint id, uint flags, out nint control);
        void GetSimpleAudioVolume(nint id, uint flags, out nint volume);
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName(out nint name);
        void SetDisplayName(nint name, nint context);
        void GetIconPath(out nint path);
        void SetIconPath(nint path, nint context);
        void GetGroupingParam(out Guid group);
        void SetGroupingParam(in Guid group, nint context);
        void RegisterAudioSessionNotification(nint callback);
        void UnregisterAudioSessionNotification(nint callback);
        void GetSessionIdentifier(out nint identifier);
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string identifier);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, nint context);
        void GetMasterVolume(out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, nint context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }
}
