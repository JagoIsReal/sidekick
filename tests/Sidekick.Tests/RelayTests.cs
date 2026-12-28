using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Newtonsoft.Json;
using Sidekick.Locations;
using Sidekick.Npcs;
using Sidekick.Relay;

namespace Sidekick.Tests;

public sealed class RelayTests
{
    private static readonly Room Room = new(23, 100, 1, null, null, null, null, null, false);

    [Theory]
    [InlineData("255.255.255.255")]
    [InlineData("rp.example.org")]
    public void CompactAndLegacyInvitationsPreserveTheEntirePinAndKey(string host)
    {
        var pin = new string('F', 64);
        var key = new string('A', 64);
        var invitation = Protocol.Invitation(host, 17443, pin, key);
        Assert.StartsWith($"{host}:17443/", invitation);
        Assert.True(invitation.Length <= 108);
        var url = $"https://{host}:17443/";
        foreach (var value in new[] { invitation, $"{url}#{pin}.{key}" })
        {
            Assert.True(RelayAddress.TryReadInvitation(value, out var address, out var decodedPin, out var decodedKey));
            Assert.Equal(url, address);
            Assert.Equal(pin, decodedPin);
            Assert.Equal(key, decodedKey);
        }
        foreach (var bad in new[] { invitation[..^1], invitation + "=", invitation + "/path",
                     invitation.Replace(":17443", ":0"), invitation.Replace(":17443", ":65536"),
                     "someone@" + invitation, invitation[..^1] + "!", "http://" + invitation })
            Assert.False(RelayAddress.TryReadInvitation(bad, out _, out _, out _));
    }

    [Fact]
    public void ServerPasswordIsOptionalSaltedAndFailsClosedOnCorruption()
    {
        var directory = Directory.CreateTempSubdirectory("SidekickPassword");
        try
        {
            var path = Path.Combine(directory.FullName, "config.dat");
            const string text = "essai épreuve 42";
            RelayPassword.Save(path, text);
            var saved = File.ReadAllText(path);
            Assert.DoesNotContain(text, saved);
            var password = RelayPassword.Load(path)!;
            Assert.True(password.Verify(Encoding.UTF8.GetBytes(text)));
            Assert.False(password.Verify([]));
            Assert.False(password.Verify("incorrect"u8));
            RelayPassword.Save(path, text);
            Assert.NotEqual(saved, File.ReadAllText(path));
            File.WriteAllText(path, "");
            Assert.Throws<InvalidDataException>(() => RelayPassword.Load(path));
            RelayPassword.Save(path, "");
            Assert.Null(RelayPassword.Load(path));
        }
        finally { directory.Delete(true); }
    }

    private static SceneNpc Actor()
    {
        var c = new CustomizeData { Race = 1, Sex = 1, Tribe = 1, Face = 1, BodyType = 1 };
        var look = new Relay.Appearance(c.Data.ToArray(), new ulong[10], new ulong[2], false, false, false);
        return new SceneNpc(Guid.NewGuid(), "Lucie", 1, 2, 3, 0, look, 0, null, false, 0, false);
    }

    [Fact]
    public void MigrationPreservesLibraryAndDoesNotJoinAutomatically()
    {
        var npc = new NpcPreset(Guid.NewGuid(), "Ana", NpcSource.Self);
        var config = new Configuration { Version = 11, LanguageCode = "fr", Npcs = [npc] };
        config.ValidateAndMigrate();
        Assert.Equal(Configuration.CurrentVersion, config.Version);
        Assert.Empty(config.Relays);
        var server = new RelayAddress(Guid.NewGuid(), "Test", "https://example.org:17443/", new string('A', 64), "AQID", false);
        var renamed = RelayAddress.Parse("  Maison  ", "", true, server)!;
        Assert.Equal(server with { Name = "Maison", Mods = true }, renamed);
        config.Relays.AddRange([renamed, renamed, server with { Id = Guid.Empty }, server with { Address = "http://example.org/" }]);
        config.Reset();
        var copy = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(config))!;
        copy.ValidateAndMigrate();
        Assert.Equal(renamed, Assert.Single(copy.Relays));
        Assert.Equal(npc, Assert.Single(copy.Npcs));
        Assert.Equal("fr", copy.LanguageCode);
    }

    [Theory]
    [InlineData("http://server:17443/")]
    [InlineData("https://server:17443/path")]
    [InlineData("https://server/?q=1")]
    [InlineData("https://guest@server/")]
    [InlineData("file:///C:/")]
    public void RejectsInvalidInvitation(string endpoint)
    {
        var hex = new string('B', 64);
        Assert.Null(RelayAddress.Parse("Test", $"{endpoint}#{hex}.{hex}", false));
        Assert.Null(RelayAddress.Parse("Test", "https://server/#broken", false));
    }

    [Fact]
    public void OnlyTheSelectedRelayIsRestoredAndDisconnectIsPersistent()
    {
        var first = new RelayAddress(Guid.NewGuid(), "First", "https://example.org/", new string('A', 64), "AQID", false);
        var second = first with { Id = Guid.NewGuid(), Name = "Second", Address = "https://example.net/" };
        var config = new Configuration { Version = 12, Relays = [first, second] };
        config.ValidateAndMigrate();
        Assert.Null(config.ActiveRelayId);
        config.ActiveRelayId = second.Id;
        var copy = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(config))!;
        copy.ValidateAndMigrate();
        Assert.Equal(second.Id, copy.ActiveRelayId);
        copy.Relays.Remove(second);
        copy.ValidateAndMigrate();
        Assert.Null(copy.ActiveRelayId);
        config.ActiveRelayId = null;
        config.ValidateAndMigrate();
        Assert.Null(config.ActiveRelayId);
    }

    [Fact]
    public void RelayRetriesBackOffUntilConnectedOrCancelled()
    {
        var retry = new RelayRetry();
        long now = 0;
        foreach (var delay in new[] { 2000, 4000, 8000, 16000, 30000, 30000 })
        {
            Assert.False(retry.Due(now));
            Assert.False(retry.Due(now + delay - 1));
            now += delay;
            Assert.True(retry.Due(now));
        }
        retry.Reset();
        Assert.False(retry.Due(now));
        Assert.True(retry.Due(now + 2000));
    }

    [Fact]
    public void MalformedScenesAreRejectedBeforeNativeAccess()
    {
        var npc = Actor();
        Assert.True(new Scene(Room, [npc]).Valid);
        Assert.True(Scene.Empty.Valid);
        Assert.False(new Scene(null, [npc]).Valid);
        Assert.False(new Scene(Room, [npc, npc]).Valid);
        Assert.False(new Scene(Room, [null!]).Valid);
        Assert.False(new Scene(Room, null!).Valid);
        Assert.False((npc with { X = float.NaN }).Valid);
        Assert.False((npc with { Scale = float.NaN }).Valid);
        Assert.False((npc with { Scale = 0 }).Valid);
        Assert.False((npc with { Scale = Protocol.MaxScale + 0.1f }).Valid);
        Assert.False((npc with { Rotation = float.PositiveInfinity }).Valid);
        Assert.False((npc with { Pitch = float.NaN }).Valid);
        Assert.False((npc with { Roll = MathF.Tau + 1 }).Valid);
        Assert.False((npc with { Name = "test\n" }).Valid);
        Assert.False((npc with { Pose = 1, Emote = 1 }).Valid);
        Assert.False((npc with { Loop = true }).Valid);
        Assert.False((npc.Look with { Body = [] }).Valid);
        Assert.False((npc.Look with { Weapons = [] }).Valid);
        var gear = new EquipmentModelId { Id = ushort.MaxValue, Variant = 255, Stain0 = 255, Stain1 = 255 };
        Assert.Equal(Relay.Appearance.EquipmentMask, gear.Value);
        npc.Look.Gear[0] = ulong.MaxValue;
        Assert.Throws<InvalidDataException>(() => RelayBundle.Native(npc.Look));
    }

    [Fact]
    public void SceneSeparatesRoomsAndInstancesButNotPlotsOutdoors()
    {
        var place = new LocationSnapshot(23, 42, 1, 200, 1, 15, null, 1, false);
        Assert.Equal(NpcController.RoomFor(place), NpcController.RoomFor(place with { Plot = 16 }));
        var indoor = place with { Indoors = true, Room = 1 };
        var room = NpcController.RoomFor(indoor);
        var owner = Guid.NewGuid();
        var guest = Guid.NewGuid();
        using var lobby = new Lobby();
        var npc = Actor();
        Assert.Empty(lobby.Sync(owner, new Scene(room, [npc]), 0)!.Scene.Actors);
        foreach (var other in new[] { room with { Instance = 2 }, room with { Territory = 24 }, room with { World = 43 },
                     room with { Plot = 16 }, room with { RoomNumber = 2 }, room with { Ward = 2 }, NpcController.RoomFor(place) })
            Assert.Empty(lobby.Sync(guest, new Scene(other, []), 1)!.Scene.Actors);
        Assert.Equal(npc, Assert.Single(lobby.Sync(guest, new Scene(room, []), 2)!.Scene.Actors));
        Assert.Null(lobby.Sync(guest, new Scene(room, [npc]), 3));
        lobby.Leave(owner);
        Assert.Empty(lobby.Sync(guest, new Scene(room, []), 4)!.Scene.Actors);
    }

    [Fact]
    public void OnlyLiveOwnersAreVisibleAndChangesReplacePreviousState()
    {
        var owner = Guid.NewGuid();
        var guest = Guid.NewGuid();
        var watch = new Scene(Room, []);
        var npc = Actor() with { Bundle = true };
        using var lobby = new Lobby();
        Assert.Equal(npc.Id, Assert.Single(lobby.Sync(owner, new Scene(Room, [npc]), 0)!.Missing));
        var loading = Assert.Single(lobby.Sync(guest, watch, 1)!.Scene.Actors);
        Assert.False(loading.Bundle);
        Assert.True(loading.Pending);
        var changed = npc with { Name = "Lou", X = 18, Rotation = 2, Scale = 1.8f, Emote = 4, Action = 2, Redraw = 1, Loop = true, Bundle = false };
        lobby.Sync(owner, new Scene(Room, [changed]), 200);
        Assert.Equal(changed, Assert.Single(lobby.Sync(guest, watch, 199 + Protocol.LeaseMs)!.Scene.Actors));
        var expired = lobby.Sync(guest, watch, 200 + Protocol.LeaseMs)!;
        Assert.Empty(expired.Scene.Actors);
        Assert.Equal(1, expired.Peers);
    }

    [Fact]
    public async Task DownloadCountsBytesAndRejectsTruncation()
    {
        var reports = new List<long>();
        var data = new byte[512 * 1024];
        using var input = new MemoryStream(data);
        using var output = new MemoryStream();
        await RelayClient.Download(input, output, data.Length, reports.Add, default);
        Assert.Equal([0L, 131072, 262144, 393216, 524288], reports);
        Assert.Equal(data.Length, output.Length);
        var sample = new DownloadProgress(Guid.NewGuid(), 12_500_000, 50_000_000);
        Assert.Equal(0.25f, sample.Fraction);
        Assert.Equal("12.5 / 50.0 MB", sample.Label);
        input.Position = 0;
        reports.Clear();
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            RelayClient.Download(input, Stream.Null, data.Length + 1, reports.Add, default));
        Assert.DoesNotContain(data.LongLength + 1, reports);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RelayClient.Download(input, Stream.Null, Protocol.MaxBundle + 1, reports.Add, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RelayClient.Download(input, Stream.Null, data.Length, reports.Add, new CancellationToken(true)));
    }

    [Fact]
    public void LargeScenesAreSharedInFullWithoutCountingLocalNpcs()
    {
        using var lobby = new Lobby();
        var owner = Guid.NewGuid();
        var guest = Guid.NewGuid();
        var actors = Enumerable.Range(0, 27).Select(_ => Actor() with { Bundle = true }).ToArray();
        var other = Enumerable.Range(0, 12).Select(_ => Actor()).ToArray();
        var mine = Enumerable.Range(0, 10).Select(_ => Actor()).ToArray();
        var missing = lobby.Sync(owner, new Scene(Room, actors), 0)!.Missing;
        Assert.Equal(actors.Select(n => n.Id), missing);
        lobby.Sync(Guid.NewGuid(), new Scene(Room, other), 1);
        var reply = lobby.Sync(guest, new Scene(Room, mine), 2)!;
        Assert.True(reply.Scene.Valid);
        Assert.Equal(actors.Concat(other).Select(n => n.Id), reply.Scene.Actors.Select(n => n.Id));
        Assert.All(reply.Scene.Actors.Take(actors.Length), npc => Assert.True(npc.Pending));
        Assert.Null(lobby.Sync(guest, new Scene(Room, [actors[^1]]), 3));
        lobby.Leave(owner);
        Assert.Equal(other, lobby.Sync(guest, new Scene(Room, mine), 4)!.Scene.Actors);
    }

    [Fact]
    public void PeerCapacityStillAllowsConnectedGuestsToSync()
    {
        using var lobby = new Lobby();
        var guest = Guid.NewGuid();
        lobby.Sync(guest, new Scene(Room, [Actor()]), 0);
        for (var i = 1; i < Protocol.MaxPeers; ++i) Assert.NotNull(lobby.Sync(Guid.NewGuid(), Scene.Empty, 0));
        Assert.Null(lobby.Sync(Guid.NewGuid(), Scene.Empty, 0));
        Assert.Equal(Protocol.MaxPeers, lobby.Sync(guest, Scene.Empty, 1)!.Peers);
    }

    [Fact]
    public void LargeBundlesAreCompressedAndRestoredExactly()
    {
        var root = Directory.CreateTempSubdirectory("SidekickLargeBundle");
        try
        {
            var file = Path.Combine(root.FullName, "large.tex");
            using (var stream = File.Create(file))
            {
                stream.SetLength(33 * 1024 * 1024);
                stream.Position = stream.Length - 1;
                stream.WriteByte(193);
            }
            var look = new NpcLook { Files = { ["chara/a.tex"] = file } };
            using var packet = new MemoryStream();
            RelayBundle.Write(packet, look, default);
            Assert.True(packet.Length < 1024 * 1024);
            packet.Position = 0;
            var unpacked = RelayBundle.Read(packet, root.FullName, Actor().Look, default);
            using var input = File.OpenRead(file);
            using var output = File.OpenRead(unpacked.Files["chara/a.tex"]);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(input), System.Security.Cryptography.SHA256.HashData(output));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void BundleSharesOneCopyOfEachResourceWithoutLocalPaths()
    {
        var root = Directory.CreateTempSubdirectory("SidekickBundle");
        try
        {
            var path = Path.Combine(root.FullName, "private-local-name.tex");
            File.WriteAllBytes(path, [2, 3, 4, 5]);
            var package = new NpcLook { State = "appearance", Files = { ["chara/a.tex"] = path, ["chara/b.tex"] = path } };
            using var stream = new MemoryStream();
            RelayBundle.Write(stream, package, default);
            Assert.DoesNotContain("private-local-name", Encoding.UTF8.GetString(stream.ToArray()));
            stream.Position = 0;
            var result = RelayBundle.Read(stream, root.FullName, Actor().Look, default);
            Assert.Equal(result.Files["chara/a.tex"], result.Files["chara/b.tex"]);
            Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(result.Files["chara/a.tex"]));
            Assert.Equal("appearance", result.State);
            stream.SetLength(stream.Length - 1);
            stream.Position = 0;
            Assert.Throws<InvalidDataException>(() => RelayBundle.Read(stream, root.FullName, Actor().Look, default));
            package.Files["../bad.tex"] = path;
            using var unsafeStream = new MemoryStream();
            RelayBundle.Write(unsafeStream, package, default);
            unsafeStream.Position = 0;
            Assert.Throws<InvalidDataException>(() => RelayBundle.Read(unsafeStream, root.FullName, Actor().Look, default));
        }
        finally { root.Delete(true); }
    }
}
