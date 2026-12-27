using System;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Controls;
using static Orbit.TransportChecks;

namespace Orbit;

sealed partial class TransportWindow
{
    internal async Task CheckSavedNetwork((string Room,string Address) original)
    {
        Step("Reuse a saved identity from a blank profile without joining or starting a VPN");
        var blank=NetworkPreferences.ActiveNetwork;
        var saved=NetworkPreferences.Networks[Guid.Empty];
        Verify(saved.Room==original.Room && saved.Self.Length==24);
        var code=await network!.CheckSlotLookup(saved);
        UpdateLayout();
        Verify(FindCenter<Button>(network,b=>AutomationProperties.GetName(b)=="Открыть мою сеть") is {IsEnabled:true});
        // Exercise the post-confirmation path without opening a modal dialog.
        SwitchNetwork(Guid.Empty,code);
        await Until(()=>Task.FromResult(network!.HasProfile));
        Verify(network!.SlotIdentity==original && network.StoredRestriction && network.RestoredInvite(code,saved));
        SwitchNetwork(blank);
        await Until(()=>Task.FromResult(network!.HasProfile));
        Verify(network!.FreshSlot && NetworkPreferences.Networks.Count==1);
    }
}

internal sealed partial class GroupNetworkWindow
{
    internal bool RestoredInvite(OrbitJoinCode code,NetworkSlot saved) =>
        mesh.Self==saved.Self && meshCodeField?.Text==code.Value && SampleIdle;

    internal async Task<OrbitJoinCode> CheckSlotLookup(NetworkSlot saved)
    {
        var slots=Host.NetworkPreferences.Networks;
        var other=Guid.NewGuid();
        try
        {
            Verify(SavedNetwork(saved.Room)?.Id==Guid.Empty);
            Verify(SavedNetwork(Guid.NewGuid().ToString("N")[..24])==null);
            slots[Guid.Empty]=saved with {Revoked=true};
            Verify(SavedNetwork(saved.Room)==null);
            slots[Guid.Empty]=saved with {Missing=true};
            Verify(SavedNetwork(saved.Room)==null);
            slots[Guid.Empty]=new(saved.Room,saved.Name,false); // Older preferences omitted Self.
            Verify(SavedNetwork(saved.Room)?.Id==Guid.Empty);
            slots[other]=saved;
            Verify(SavedNetwork(saved.Room,saved.Self)?.Id==other);
        }
        finally { slots.Remove(other);slots[Guid.Empty]=saved; }
        var raw=JsonSerializer.SerializeToUtf8Bytes(new {Code="ORB3.fixture",saved.Room,Target=saved.Self,Name="Different name"});
        var invite="OG3."+Convert.ToBase64String(raw).TrimEnd('=').Replace('+','-').Replace('/','_');
        Verify(FillMeshCode(invite,false)==null && meshCodeField?.Text==invite);
        Verify(await MeshCommand("answer",code:invite,alias:"Fixture") is {Error.Length:>0,Room:"",Pending:null} blocked &&
               blocked.Error.Contains("уже сохранена"));
        return OrbitJoinCode.Parse(invite)!;
    }
}
