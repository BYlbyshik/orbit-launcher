namespace Orbit;

sealed partial class OrbitSession
{
    const string GroupNetworkPage = "orbit-group-network";
    GroupNetworkWindow? groupNetworkWindow;

    void OpenGroupNetwork()
    {
        if (exiting || preview || !TransportWindow.Available) return;
        HideLauncherImmediately();
        NetworkWindow().Present();
    }

    async void RestoreGroupNetwork()
    {
        if (preview || networkPreview || !TransportWindow.Available) return;
        try
        {
            var folder=System.IO.Path.Combine(Catalog.Data,"group-network");
            bool start=await System.Threading.Tasks.Task.Run(() =>
                CoordinationProfile.Read(folder) is {Enabled:true, Startup:true, Own:not null});
            if (start && !exiting && groupNetworkWindow==null) NetworkWindow().StartHidden();
        }
        catch (System.Exception ex) when (ex is System.Security.Cryptography.CryptographicException or
            System.IO.InvalidDataException or System.IO.IOException or System.UnauthorizedAccessException or System.Text.Json.JsonException) { }
    }

    GroupNetworkWindow NetworkWindow()
    {
        if (groupNetworkWindow is null)
        {
            var window = new GroupNetworkWindow(launcher.FontFamily);
            groupNetworkWindow = window;
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(groupNetworkWindow, window)) groupNetworkWindow = null;
            };
        }
        return groupNetworkWindow;
    }
}
