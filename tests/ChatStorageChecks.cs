using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbit;

// No production profile, registry changes, certificate store, network or UI.
static class ChatStorageChecks
{
    static void Check(bool good, string note)
    {
        if (!good) throw new InvalidOperationException(note);
    }

    static void RejectWithoutChanging(string file, byte[] bad)
    {
        File.WriteAllBytes(file,bad);
        try { ChatProfileStorage.Load(file); throw new Exception("Accepted damaged data."); }
        catch (InvalidDataException) { }
        Check(bad.SequenceEqual(File.ReadAllBytes(file)), "Unreadable profile overwritten.");
    }

    static void Main()
    {
        var dir = Directory.CreateTempSubdirectory("orbit-chat-storage-").FullName;
        var path = Path.Combine(dir, "profile.json");
        var peer = new string('B',64);
        var now = DateTimeOffset.UtcNow;
        var chat = new ChatMessage(Guid.NewGuid(),peer,"PRIVATE-CHAT-SECRET Привет 🌙",now,false,true) { Unread = true };
        var fixture = new ChatProfile("PRIVATE-USER",false,new[] {new ChatContact(peer,"Mira",[])},new[] {
            chat, new ChatMessage(Guid.NewGuid(),peer,"OUTBOX-PRIVATE",now,true,false) })
        {
            HistoryRevision=8, Receipts=[new(chat.Id,peer,null)],
            Attachments=[new ChatAttachment(Guid.NewGuid(), peer, "PRIVATE-FILE.jpg",8,new string('0',64),now,false)
                { Caption="PRIVATE-CAPTION" }]
        };
        Check(!File.Exists(path) && ChatProfileStorage.Load(path).Messages.Length==0 && !File.Exists(path),"New profile.");
        var plain = JsonSerializer.SerializeToUtf8Bytes(fixture);
        File.WriteAllBytes(path,plain);
        using (var app = new LocalMessenger(dir, ChatIdentity.Create(), () => []))
        {
            Check(JsonSerializer.SerializeToUtf8Bytes(app.Profile).SequenceEqual(plain), "Legacy migration changed state.");
            var saved = File.ReadAllBytes(path);
            Check(saved[0]=='[' && !Encoding.UTF8.GetString(saved).Contains("PRIVATE"), "Readable profile leaked.");
            try { JsonSerializer.Deserialize<ChatProfile>(saved); throw new Exception("Legacy app accepted encrypted JSON."); }
            catch (JsonException) { }
            Check(!File.Exists(path+".tmp"), "Stale migration temp file.");
            app.SetContactAlias(peer,"PRIVATE-ALIAS");
            Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("PRIVATE"), "Normal writes are readable.");
            var original=File.ReadAllBytes(path);
            using (var lease = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                try { app.SetContactAlias(peer,"unsaved"); throw new Exception("Replaced a locked profile."); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            Check(original.SequenceEqual(File.ReadAllBytes(path)) && app.Profile.Contacts[0].Alias=="PRIVATE-ALIAS", "Failed commit changed data.");
        }
        using (var app = new LocalMessenger(dir, ChatIdentity.Create(), () => []))
        {
            Check(app.Profile.Contacts[0].Alias=="PRIVATE-ALIAS" && app.Profile.Attachments[0].Caption=="PRIVATE-CAPTION" &&
                app.Profile.Messages[1].Waiting && app.Profile.Messages[0].Unread && app.Profile.HistoryRevision==8,"Reload lost state.");
        }
        Console.WriteLine("PASS legacy migration, incompatible old reader, unread markers, outbox, attachment metadata, failed replace and reopen");
        var server=new ContactServer("https://coordinator.example.org",Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var pin=new ContactPin(peer,Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),server.Server);
        ChatProfileStorage.Save(path,fixture with { Coordinator=server,DirectPins=[pin] });
        using (var app = new LocalMessenger(dir,ChatIdentity.Create(),()=>[]))
        {
            Check(app.ActiveCoordinator==server && app.DirectPin(peer)==pin && app.NetworkCoordinator=="","Legacy server opted into networks.");
            app.SaveCoordinator(server,true);
            Check(app.NetworkCoordinator==server.Server && app.DirectPin(peer)==pin,"Sharing the server lost the contact.");
        }
        using (var app = new LocalMessenger(dir,ChatIdentity.Create(),()=>[]))
        {
            Check(app.NetworkCoordinator==server.Server && app.DirectPin(peer)==pin,"Network preference was lost on restart.");
            app.SaveCoordinator(null);
            Check(app.ActiveCoordinator==null && app.SetupCoordinator==null && app.NetworkCoordinator=="" && app.DirectPin(peer)==null,
                "Paused coordinator still usable.");
        }
        using (var app = new LocalMessenger(dir,ChatIdentity.Create(),()=>[]))
        {
            Check(app.Profile.Coordinator==server && app.ActiveCoordinator==null && app.NetworkCoordinator=="" &&
                app.Profile.RestoreNetworks && app.Profile.DirectPins.Single()==pin,"Pausing discarded bindings or did not persist.");
            app.SaveCoordinator(server with {Server="https://different.example.org"});
            Check(app.DirectPin(peer)==null && app.NetworkCoordinator=="","A replacement server silently inherited previous grants.");
            app.SaveCoordinator(server);
            Check(app.DirectPin(peer)==pin && app.NetworkCoordinator=="","Saved chat identity not restored.");
        }
        Console.WriteLine("PASS shared server opt-in, independent pause, encrypted profile restart and pinned contact preservation");
        RejectWithoutChanging(path,"{}"u8.ToArray());
        RejectWithoutChanging(path,JsonSerializer.SerializeToUtf8Bytes(fixture with { Messages=[null!] }));
        RejectWithoutChanging(path,JsonSerializer.SerializeToUtf8Bytes(fixture with { Contacts=[null!] }));
        RejectWithoutChanging(path,"["u8.ToArray());
        RejectWithoutChanging(path,JsonSerializer.SerializeToUtf8Bytes(new object[]{"Orbit/LocalChat/DPAPI/2",new byte[]{1,2}}));
        var entropy = "Orbit/LocalChat/DPAPI/1";
        var wrong = ProtectedData.Protect(plain, "Unrelated"u8.ToArray(), DataProtectionScope.CurrentUser);
        RejectWithoutChanging(path,JsonSerializer.SerializeToUtf8Bytes(new object[]{entropy,wrong}));
        var oversized = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(oversized,ChatProfileStorage.MaximumBytes+1);
        var packed = ProtectedData.Protect(oversized, Encoding.UTF8.GetBytes(entropy+"/br"), DataProtectionScope.CurrentUser);
        RejectWithoutChanging(path,JsonSerializer.SerializeToUtf8Bytes(new object[]{entropy+"/br",packed}));
        Check(!File.Exists(path+".tmp"), "Temporary plaintext left behind.");
        Console.WriteLine("PASS unreadable profiles, unsupported versions, wrong DPAPI context and oversized decompression preserve the original");
        var random = new Random(11);
        string BuildText()
        {
            var chars=new char[2000];
            for(int i=0;i<chars.Length;i++) chars[i]=(char)('а'+random.Next(32));
            return new string(chars);
        }
        var many = fixture with { Messages=Enumerable.Range(0,500).Select(i=>chat with { Id=Guid.NewGuid(), Text=BuildText() }).ToArray() };
        byte[] legacy = JsonSerializer.SerializeToUtf8Bytes(many);
        Check(legacy.Length > 5_000_000 && legacy.Length < ChatProfileStorage.MaximumBytes, "Large fixture size.");
        var full = new byte[ChatProfileStorage.MaximumBytes];
        Array.Copy(legacy,full,legacy.Length);
        Array.Fill(full,(byte)' ',legacy.Length,full.Length-legacy.Length);
        File.WriteAllBytes(path,full);
        var sw=Stopwatch.StartNew();
        var migrated=ChatProfileStorage.Load(path);
        Console.WriteLine($"8 MiB legacy migration with verification {sw.ElapsedMilliseconds} ms");
        Check(migrated.Messages.Length==500&&JsonSerializer.SerializeToUtf8Bytes(migrated).SequenceEqual(legacy), "Large migration.");
        var oldPoll=Measure(()=>ChatIdentity.ReplaceFile(Path.Combine(dir,"legacy-benchmark.tmp"),JsonSerializer.SerializeToUtf8Bytes(many)));
        var secureSave=Measure(()=>ChatProfileStorage.Save(path,many));
        var secureRead=Measure(()=>ChatProfileStorage.Load(path));
        Check(JsonSerializer.SerializeToUtf8Bytes(ChatProfileStorage.Load(path)).SequenceEqual(legacy),"Large profile reload.");
        long bytes=new FileInfo(path).Length;
        Console.WriteLine($"Large profile median of 5 saves. Old {oldPoll:F1} ms, DPAPI {secureSave:F1} ms, protected read {secureRead:F1} ms. Legacy {legacy.Length} B, protected {bytes} B");
        Console.WriteLine($"Small profile median of 5 saves {Measure(()=>ChatProfileStorage.Save(path,fixture)):F1} ms");
        Check(plain.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(ChatProfileStorage.Load(path))),"Small profile reload.");
        var valid=File.ReadAllBytes(path);
        try {ChatProfileStorage.Save(path,fixture with {Name=new string('x',ChatProfileStorage.MaximumBytes+1)}); throw new Exception("Oversized write accepted.");}
        catch(InvalidDataException) {}
        Check(valid.SequenceEqual(File.ReadAllBytes(path)),"Oversized save damaged profile.");
        Console.WriteLine("PASS profile at exact legacy limit and protection against oversized writes");
        File.Delete(Path.Combine(dir,"legacy-benchmark.tmp"));
        File.Delete(path);
        Directory.Delete(dir);
    }

    static double Measure(Action action)
    {
        action();
        double[] times=new double[5];
        for(int i=0;i<times.Length;i++)
        {
            long start=Stopwatch.GetTimestamp();
            action();
            times[i]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        return times.Order().ElementAt(2);
    }
}
