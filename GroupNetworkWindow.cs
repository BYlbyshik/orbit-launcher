using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

internal sealed record GroupStatus
{
    public OrbitDiagnostics.Signal[]? Diagnostics { get; set; }
    public string AvatarData { get; set; } = "";
    public string Room { get; init; } = "";
    public string Self { get; init; } = "";
    public string Name { get; init; } = "";
    public string Alias { get; init; } = "";
    public string Address { get; init; } = "";
    public string Error { get; init; } = "";
    public string Coordination { get; init; } = "";
    public string Stun { get; init; } = "";
    public bool Share { get; init; }
    public bool Founder { get; init; }
    public bool Managed { get; init; }
    public bool NeedsApproval { get; init; }
    public bool Revoked { get; init; }
    public bool CanInvite { get; init; }
    public string OwnerID { get; init; } = "";
    public GroupMember[] Forgotten { get; init; } = [];
    internal bool Admin => Established && Managed && Founder && CanInvite && !Revoked && !NeedsApproval;
    public bool Starting { get; init; }
    public bool Active { get; init; }
    public bool Ready { get; init; }
    public bool Joining { get; init; }
    public GroupMember[] Members { get; init; } = [];
    public GroupText[] SentMessages { get; init; } = [];
    public GroupText[] Messages { get; init; } = [];
    public bool MCPEnabled { get; init; }
    public string MCPEndpoint { get; init; } = "";
    public GroupMcpEvent[] MCPEvents { get; set; } = [];
    public string MCPToken { get; set; } = "";
    public GroupHint[] Hints { get; init; } = [];
    public bool DirectoryReady { get; init; }
    public GroupDirectoryEntry[] Directory { get; init; } = [];
    public GroupBridgeOffer[] Offers { get; init; } = [];
    public GroupPending? Pending { get; init; }
    public bool Established => Room.Length != 0 && Self.Length != 0 && !Joining;
    public override string ToString() => nameof(GroupStatus);
}

internal sealed record GroupMcpEvent
{
    public long Seq { get; init; }
    public string ID { get; init; } = "";
    public string Peer { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string Text { get; init; } = "";
    public bool Self { get; init; }
    public override string ToString() => nameof(GroupMcpEvent);
}

internal sealed record GroupText
{
    public string ID { get; init; } = "";
    public string Peer { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string Text { get; init; } = "";
    public override string ToString() => nameof(GroupText);
}

internal sealed record GroupMember
{
    public string Avatar { get; init; } = "";
    public string AvatarOwn { get; init; } = "";
    public bool AvatarKnown { get; init; }
    public bool AvatarOwnKnown { get; init; }
    public bool AvatarRequested { get; init; }
    public bool AvatarReady { get; init; }
    public string ID { get; init; } = "";
    public string Name { get; init; } = "";
    public string Address { get; init; } = "";
    public string Phase { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string Binding { get; init; } = "";
    public bool Founder { get; init; }
    public bool Approved { get; init; }
    public bool CanRevoke { get; init; }
    public bool Allowed { get; init; }
    public bool CanRequestVPN { get; init; }
    public string VPNRequest { get; init; } = "";
    public bool VPNRequested { get; init; }
    public string VPNReply { get; init; } = "";
    public bool Remote { get; init; }
    public bool Linked { get; init; }
    internal bool Recovering => Linked && Phase=="recovering";
    public bool MCPReady { get; init; }
    public string ChatBinding { get; init; } = "";
    public string ChatProof { get; init; } = "";
    public string[] TextReceipts { get; init; } = [];
    public bool MediaReady { get; init; }
    public bool IncomingCall { get; init; }
    public bool IncomingFile { get; init; }
    public bool Active { get; init; }
    public ulong Tx { get; init; }
    public ulong Rx { get; init; }
    public override string ToString() => nameof(GroupMember);
}

internal sealed record GroupPending
{
    public string PathHint { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string Peer { get; init; } = "";
    public string Session { get; init; } = "";
    public string Code { get; init; } = "";
    public string Verify { get; init; } = "";
    public string Name { get; init; } = "";
    public string Stage { get; init; } = "";
    public int Seconds { get; init; }
    public bool Local { get; init; }
    public bool Remote { get; init; }
    public bool Capable { get; init; }
    public bool Bridged { get; init; }
    public bool Coordinated { get; init; }
    public bool Recovery { get; init; }
    public bool Allowed { get; init; }
    public string ViaName { get; init; } = "";
    public override string ToString() => nameof(GroupPending);
}

internal sealed record GroupHint
{
    public string ID { get; init; } = "";
    public string Alias { get; init; } = "";
    public byte Slot { get; init; }
    public bool Share { get; init; }
    public string Via { get; init; } = "";
    public string ViaName { get; init; } = "";
    public string Ticket { get; init; } = "";
    public override string ToString() => nameof(GroupHint);
}

// A directory handle is only usable via the current administrator link.
// Never use it as a peer ID, a contact or a display name.
internal sealed record GroupDirectoryEntry
{
    public string Handle { get; init; } = "";
    public string Name { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string Run { get; init; } = "";
    public bool Online { get; init; }
    public bool CanRequest { get; init; }
    public bool Incoming { get; init; }
    public bool Outgoing { get; init; }
    internal string Label => string.IsNullOrWhiteSpace(Name) ? "Участник сети" : Name;
    public override string ToString() => nameof(GroupDirectoryEntry);
}

internal sealed record GroupBridgeOffer
{
    public string Peer { get; init; } = "";
    public string Alias { get; init; } = "";
    public string Via { get; init; } = "";
    public string ViaName { get; init; } = "";
    public string Ticket { get; init; } = "";
    public string Run { get; init; } = "";
    public bool Internet { get; init; }
    public override string ToString() => nameof(GroupBridgeOffer);
}

internal sealed partial class GroupNetworkWindow : System.Windows.Controls.UserControl
{
    readonly DispatcherTimer meshPoll = new(DispatcherPriority.Background);
    readonly DispatcherTimer meshNetworkDelay = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2.5) };
    bool meshNetworkAvailable = true;
    bool meshRequestFailed;
    readonly SemaphoreSlim meshGate = new(1, 1);
    readonly HttpClient meshClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    GroupStatus mesh = new();
    TransportSession? meshHost;
    string? meshEndpoint;
    bool meshClosed, meshLoaded, manualBusy;
    partial void MeshUpdated(GroupStatus status);
    partial void MeshStopped();
    partial void MeshManual(string action, string peer);
    partial void OpenNetworkCoordination();

    internal TransportWindow Host { get; }

    internal GroupNetworkWindow(TransportWindow host)
    {
        Host = host;
        FontFamily = host.FontFamily;
        BuildMeshWindow();
        meshPoll.Tick += (_, _) => PollMesh();
        meshNetworkDelay.Tick += (_, _) =>
        {
            meshNetworkDelay.Stop();
            if (!meshClosed && meshEndpoint != null && meshNetworkAvailable)
            {
                localPriority.Reset();
                coordinator?.NetworkRestored();
            }
        };
        IsVisibleChanged += (_, _) => { if (IsVisible && meshLoaded && !meshClosed) DrawMesh(); };
    }

    // Wi-Fi changes can report IPv4, IPv6 and availability separately. Wait
    // for the new route to settle, including while the panel is hidden.
    void MeshNetworkChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted) return;
        bool? available = (e as NetworkAvailabilityEventArgs)?.IsAvailable;
        OrbitDiagnostics.Record("network","interface", available switch { true => "online", false => "offline", _ => "changed" });
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (meshClosed || meshEndpoint == null) return;
            meshNetworkDelay.Stop();
            if (available.HasValue) meshNetworkAvailable = available.Value;
            if (meshNetworkAvailable) meshNetworkDelay.Start();
        }, DispatcherPriority.Background);
    }

    void StopMeshNetworkWatch()
    {
        meshNetworkDelay.Stop();
        NetworkChange.NetworkAddressChanged -= MeshNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= MeshNetworkChanged;
    }

    internal void Close()
    {
        if (meshClosed) return;
        meshClosed = true;
        ClearRoomChecks();
        StopMcp();
        StopMeshNetworkWatch();
        Host.TrimChats(true);
        RefreshOrbitLan(null);
        StopDirectory();
        meshPoll.Stop();
        meshHost?.Stop();
        meshClient.Dispose();
        foreach (var chat in new System.Collections.Generic.List<ThreadPanel>(networkChats.Values)) chat.Dispose();
        MeshStopped();
        meshEndpoint = null;
        mesh = new();
        Host.NetworkClosed(this);
    }

    internal void RefreshPanel()
    {
        if (meshClosed) return;
        if (meshLoaded) DrawMesh();
        StartHidden();
    }

    internal bool HasProfile => meshLoaded;
    internal bool Failed => meshHost?.Ended.IsCompleted == true;

    // Starting the local coordinator never starts an adapter or opens a window.
    internal async void StartHidden()
    {
        if (meshClosed || meshHost != null) return;
        OrbitDiagnostics.Record("network","start");
        var host = meshHost = new TransportSession(group:true,groupSlot:Host.NetworkPreferences.ActiveNetwork);
        var address = await host.Ready;
        if (meshClosed) return;
        if (address != null)
        {
            meshEndpoint = address.Root + "group";
            try
            {
                NetworkChange.NetworkAddressChanged += MeshNetworkChanged;
                NetworkChange.NetworkAvailabilityChanged += MeshNetworkChanged;
            }
            catch (Exception ex) when (ex is NetworkInformationException or System.Net.Sockets.SocketException)
            {
                // The normal polling loop can still recover on a later retry.
                StopMeshNetworkWatch();
            }
            PollMesh();
            await host.Ended;
        }
        if (meshClosed) return;
        meshPoll.Stop();
        meshEndpoint = null;
        StopMeshNetworkWatch();
        meshLoaded = false;
        ClearRoomChecks();
        StopMcp();
        Host.TrimChats(true);
        RefreshOrbitLan(null);
        StopDirectory();
        MeshStopped();
        Host.DropRoomViews();
        MeshUnavailable("Сетевой модуль остановлен. Отключите сеть и откройте вкладку заново.");
        Host.NetworkLoaded(this);
    }

    async void PollMesh()
    {
        meshPoll.Stop();
        if (meshClosed || meshEndpoint == null) return;
        if (meshGate.CurrentCount != 0 && await MeshCommand("") != null) RefreshAvatars();
        if (meshClosed || meshEndpoint == null) return;
        meshPoll.Interval = TimeSpan.FromMilliseconds(mesh.Pending != null ? 520 :
            Host.ReadingRoom || mcpWindow is { IsActive: true } ? 740 :
            IsVisible && Host.WindowState != WindowState.Minimized ? 1250 : 2400);
        meshPoll.Start();
    }

    bool MayCommand(string action, string peer, string ticket, string session = "")
    {
        if (mesh.Revoked) return action is "" or "leave" or "stop" or "cancel";
        if (action.StartsWith("avatar-", StringComparison.Ordinal))
            return mesh.Members.Any(m => m.ID == peer && m.Ticket == ticket && CanExchangeAvatar(m)) &&
                (action is "avatar-publish" or "avatar-send" || avatarMember == peer);
        if (action is "vpn-request" or "vpn-accept" or "vpn-decline" or
            "directory-request" or "directory-accept" or "directory-decline")
            return NetworkRoster.CanSend(mesh,action,peer,ticket,session);
        if (action == "chat-proof") return mesh.Managed && mesh.Established && !mesh.NeedsApproval &&
            mesh.Members.Any(m=>m.ID==peer && m.Approved && m.Linked && m.Ticket==ticket && m.ChatBinding.Length==64);
        if (action.StartsWith("mcp-", StringComparison.Ordinal)) return MayCommandMcp(action, peer, ticket);
        if (action is "vpn-on" or "vpn-off" or "forget" or "disconnect")
            return mesh.Established && Array.Exists(mesh.Members,m=>m.ID==peer && m.Ticket==ticket &&
                (action=="forget" || m.Approved) && (action!="disconnect" || m.Linked));
        if (action == "recover") return mesh.Established && mesh.Managed && !mesh.NeedsApproval &&
            (mesh.Pending == null || !mesh.Pending.Coordinated && mesh.Pending.Peer==peer && IsReturning(mesh.Pending.Ticket)) &&
            Array.Exists(mesh.Members,m=>m.ID == peer && m.Approved && m.Ticket == ticket);
        if (action == "offer-member") return mesh.Established && mesh.Managed && !mesh.NeedsApproval;
        if (action == "offer" && peer.Length == 0) return mesh.Admin;
        if (action != "revoke-member") return true;
        bool Match(GroupMember m) => m.CanRevoke && !m.Founder && m.ID == peer && m.Ticket == ticket;
        return mesh.Admin && mesh.Pending == null && peer.Length != 0 && peer != mesh.Self &&
            (Array.Exists(mesh.Members, Match) || Array.Exists(mesh.Forgotten, Match));
    }

    // Commands share a single ordered queue. Preserve the room and ticket seen by
    // the originating control, even if an earlier response changes the screen.
    async Task<GroupStatus?> MeshCommand(string action, string code = "", string peer = "",
        string ticket = "", string session = "", string alias = "", string name = "", bool share = false, string stun = "",
        Action<string>? receiveMcpToken = null, string[]? paused = null, Action<string>? receiveAvatar = null)
    {
        Dispatcher.VerifyAccess();
        if (meshClosed || meshEndpoint == null) return null;
        string room = mesh.Room, self = mesh.Self, api = mesh.MCPEndpoint;
        GroupMcpEvent[] mcpEvents;
        await meshGate.WaitAsync();
        try
        {
            if (meshClosed || meshEndpoint == null || mesh.Room != room || mesh.Self != self ||
                !MayCommand(action, peer, ticket, session)) return null;
            if (action == "chat-proof" && (mesh.Self!=self || !mesh.Members.Any(m=>m.ID==peer && m.ChatBinding==session))) return null;
            if (action.StartsWith("mcp-", StringComparison.Ordinal) && mesh.Self != self) return null;
            if (action.StartsWith("mcp-api-", StringComparison.Ordinal) && mesh.MCPEndpoint != api) return null;
            // Directory and bot flows also reach this queue without the manual
            // form. Never allocate another identity in an already saved room.
            if (action=="answer" && room=="" && ReadInvite(code) is {} card &&
                SavedNetwork(card.Room,card.Target) is {} existing)
            {
                string message=$"Сеть «{existing.Profile.Name}» уже сохранена. Откройте её в «Мои сети» и повторите подключение.";
                MeshNotice(message);
                return mesh with { Error=message };
            }
            using var request = new HttpRequestMessage(action == "" ? HttpMethod.Get : HttpMethod.Post, meshEndpoint);
            if (action != "")
            {
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Action = action, Room = room, Code = code, Peer = peer, Ticket = ticket,
                    Session = session, Alias = alias, Name = name, Share = share, Stun = stun, Paused = paused
                }, action == "avatar-send" ? AvatarJson : null));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            using var response = await meshClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            GroupStatus? state;
            try { state = JsonSerializer.Deserialize<GroupStatus>(bytes); }
            finally { if (action == "mcp-api-token") Array.Clear(bytes); }
            if (meshClosed || meshEndpoint == null || state == null) return null;
            OrbitDiagnostics.FromTransport(state.Diagnostics);
            state.Diagnostics = null;
            if (meshRequestFailed) OrbitDiagnostics.Record("network","ipc","restored");
            meshRequestFailed = false;
            if (OrbitDiagnostics.Enabled)
            {
                if (!meshLoaded || state.Established != mesh.Established || state.Revoked != mesh.Revoked ||
                    state.NeedsApproval != mesh.NeedsApproval || state.Active != mesh.Active || state.Joining != mesh.Joining)
                    OrbitDiagnostics.Record("network","membership", state.Revoked ? "revoked" : state.NeedsApproval ? "approval" :
                        state.Joining ? "joining" : state.Active ? "vpn" : state.Established ? "joined" : "none");
                if (mesh.Pending?.Stage != state.Pending?.Stage)
                    OrbitDiagnostics.Record("network","handshake",state.Pending?.Stage switch
                    {
                        null => "end", "offer" => "offer", "answer" => "answer", "checking" => "checking",
                        "verify" => "verify", "allow" => "allow", "failed" => "failed", _ => "pending"
                    });
                if (state.Members is { } peers)
                {
                    if (!meshLoaded || peers.Length != mesh.Members.Length)
                        OrbitDiagnostics.Record("network","members","count",peers.Length);
                    int linked = peers.Count(m => m.Linked && !m.Recovering);
                    if (!meshLoaded || linked != mesh.Members.Count(m => m.Linked && !m.Recovering))
                        OrbitDiagnostics.Record("network","linked","count",linked);
                }
            }
            string avatar = state.AvatarData;
            state.AvatarData = "";
            if (action == "avatar-read" && !string.IsNullOrEmpty(avatar) && state.Room == room && state.Self == self &&
                state.Members?.Any(m => m.ID == peer && m.Ticket == ticket && m.AvatarKnown && m.Avatar == code &&
                    m.Linked && m.Approved && !m.Recovering) == true && !state.Revoked && !state.NeedsApproval)
                receiveAvatar?.Invoke(avatar);
            // Neither the ordinary inbox nor coordination observers retain MCP
            // text or credentials. Only the explicit copy action gets a token.
            mcpEvents = state.MCPEvents ?? [];
            state.MCPEvents = [];
            string token = state.MCPToken;
            state.MCPToken = "";
            if (action == "mcp-api-token" && !string.IsNullOrEmpty(token) && state is { MCPEnabled: true, Error: "" } &&
                NetworkMcpAccount.Available(state) && state.Room == room && state.Self == self && state.MCPEndpoint == api)
                receiveMcpToken?.Invoke(token);
            mesh = state with { Members = state.Members ?? [], Forgotten = state.Forgotten ?? [], Hints = state.Hints ?? [],
                Directory = state.Directory ?? [], Offers = state.Offers ?? [], Messages = state.Messages ?? [] };
            meshLoaded = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or ObjectDisposedException)
        {
            if (!meshRequestFailed || action.Length != 0) OrbitDiagnostics.Failure("network","ipc",ex);
            meshRequestFailed = true;
            if (!meshClosed && meshEndpoint != null) MeshNotice("Нет ответа от сетевого модуля. Проверяем связь…");
            return null;
        }
        finally { meshGate.Release(); }

        var current = mesh;
        UpdateMcp(current, mcpEvents);
        Host.RememberNetwork(current);
        if (IsVisible && Host.WindowState != WindowState.Minimized) DrawMesh();
        Host.NetworkLoaded(this);
        MeshUpdated(current);
        RefreshOrbitLan(current);
        RefreshNativeThreads();
        Host.SetNetworkBadge();
        Host.UpdateRoomThreads(this);
        RefreshDirectoryStatus(current);
        return current;
    }

    async void ManualMesh(string action, string code = "", string peer = "", string ticket = "",
        string session = "", string alias = "", string name = "", bool share = false, string stun = "",bool publish = false)
    {
        if (!meshLoaded || meshClosed || manualBusy) return;
        string operation = action switch
        {
            "answer" or "finish" or "offer" or "offer-member" or "cancel" or "verify" or "allow" or
            "recover" or "create" or "leave" or "forget" or "revoke-member" or "disconnect" or "reject" or
            "pause" or "vpn-request" or "vpn-allow" or "vpn-deny" or "start" or "stop" => action,
            _ => "action"
        };
        OrbitDiagnostics.Record("network",operation,"requested");
        if (!MayCommand(action, peer, ticket, session))
        {
            OrbitDiagnostics.Record("network",operation,"stale");
            MeshNotice("Состояние сети изменилось. Проверьте участника и повторите действие.");
            return;
        }
        if (action is "answer" or "finish" || action=="recover" && code.Length>0)
        {
            if (OrbitJoinCode.Parse(code) is not { Network:true } parsed || parsed.Answer != (action == "finish"))
            { OrbitDiagnostics.Record("network",operation,"invalid-code"); MeshNotice("Нужен полный код для этого шага."); return; }
            code = parsed.Value;
        }
        manualBusy = true;
        meshBody.IsEnabled = false;
        try
        {
            if (action=="recover" && mesh.Pending is {} prior)
            {
                var room=mesh.Room;
                var stopped=await MeshCommand("cancel",peer:peer,ticket:prior.Ticket);
                if (stopped==null || meshClosed || stopped.Room!=room || stopped.Pending!=null || stopped.Error.Length>0) return;
            }
            // Never drop stored bot bindings, keys or messages before the
            // network module has accepted the matching destructive command.
            bool remove=action is "leave" or "forget" or "revoke-member";
            if (!remove && !(action=="cancel" && mesh.Pending?.Recovery==true)) MeshManual(action, peer);
            var result = await MeshCommand(action, code.Trim(), peer, ticket, session, alias.Trim(), name.Trim(), share, stun.Trim());
            OrbitDiagnostics.Record("network",operation,result == null ? "unavailable" : result.Error.Length > 0 ? "failed" : "accepted");
            if (!meshClosed && result is { Error.Length:0 } && remove) MeshManual(action, peer);
            if (!meshClosed && result is { Error.Length:0 } && action=="create" && result.Established)
                PublishDirectory(publish);
            if (!meshClosed && result is { Error.Length:0 } && action=="leave") Host.ForgetCurrentSlot();
            if (result != null && result.Error.Length == 0 && action is "create" or "leave" or "answer" or "settings" or "cancel" or "recover")
                MeshPage("home");
        }
        finally
        {
            manualBusy = false;
            meshBody.IsEnabled = true;
            RefreshDirectory();
        }
    }
}
