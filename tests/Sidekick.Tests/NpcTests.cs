using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using K4os.Compression.LZ4;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Moq;
using Newtonsoft.Json;
using Sidekick.Npcs;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Sidekick.Tests;

public sealed class NpcTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("SidekickNpcTests");
    private NpcLibrary Library => new(root.FullName);
    private static NpcLook Base()
    {
        var c = new CustomizeData { Race = 1, Sex = 1, Tribe = 1, Face = 1, BodyType = 1, Height = 50 };
        return new NpcLook { Customize = c.Data.ToArray() };
    }

    [Fact]
    public void MigrationAndRoundTripPersistOnlyValidPresets()
    {
        var configuration = JsonConvert.DeserializeObject<Configuration>("""{"Version":10,"LanguageCode":"fr","Enabled":false}""")!;
        configuration.ValidateAndMigrate();
        Assert.Empty(configuration.Npcs);
        Assert.Equal("fr", configuration.LanguageCode);
        Assert.False(configuration.Enabled);
        var design = new NpcPreset(Guid.NewGuid(), "The Keeper", NpcSource.Design, Guid.NewGuid());
        configuration.Npcs.AddRange([design, design, design with { Id = Guid.Empty },
            design with { Id = Guid.NewGuid(), DesignId = Guid.Empty }]);
        configuration.Reset();
        var json = JsonConvert.SerializeObject(configuration);
        Assert.DoesNotContain("Position", json);
        Assert.DoesNotContain("Spawn", json);
        var restored = JsonConvert.DeserializeObject<Configuration>(json)!;
        restored.ValidateAndMigrate();
        Assert.Equal(design, Assert.Single(restored.Npcs));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("test\n")]
    [InlineData("NPC###bad")]
    public void InvalidName(string name) => Assert.False(NpcPreset.ValidName(name));

    [Theory]
    [InlineData(null, "", false)]
    [InlineData(null, "old.mcdf", false)]
    [InlineData(NpcSource.Self, "", true)]
    [InlineData(NpcSource.Mcdf, "", false)]
    [InlineData(NpcSource.Chara, "  ", false)]
    [InlineData(NpcSource.Mcdf, "example.chara", false)]
    [InlineData(NpcSource.Chara, "example.chara", true)]
    [InlineData(NpcSource.Mcdf, "example.MCDF", true)]
    [InlineData(NpcSource.Design, "", false)]
    public void CreationRequiresAnExplicitAppearance(NpcSource? source, string file, bool valid) =>
        Assert.Equal(valid, NpcPreset.HasAppearance(source, file));

    [Fact]
    public void AutomaticNamesSkipUsedLettersAndReuseGapsWhenCreatingOrRenaming()
    {
        var first = new NpcPreset(Guid.NewGuid(), "pnj a", NpcSource.Self);
        var third = new NpcPreset(Guid.NewGuid(), "PNJ C", NpcSource.Mcdf);
        var library = new List<NpcPreset> { first, third };
        Assert.Equal("PNJ B", NpcPreset.NextName(library, "PNJ {0}"));
        Assert.Equal("PNJ A", NpcPreset.NextName(library, "PNJ {0}", first.Id));
        Assert.Equal("NPC A", NpcPreset.NextName(library, "NPC {0}"));
        library.Add(new NpcPreset(Guid.NewGuid(), "PNJ B", NpcSource.Chara));
        Assert.Equal("PNJ D", NpcPreset.NextName(library, "PNJ {0}"));
        library.Remove(third);
        Assert.Equal("PNJ C", NpcPreset.NextName(library, "PNJ {0}"));
    }

    [Fact]
    public void AutomaticNamesContinuePastZ()
    {
        var library = Enumerable.Range('A', 26).Select(letter =>
            new NpcPreset(Guid.NewGuid(), $"PNJ {(char)letter}", NpcSource.Self)).ToList();
        Assert.Equal("PNJ AA", NpcPreset.NextName(library, "PNJ {0}"));
        library.Add(new NpcPreset(Guid.NewGuid(), "PNJ AA", NpcSource.Self));
        Assert.Equal("PNJ AB", NpcPreset.NextName(library, "PNJ {0}"));
    }

    [Fact]
    public void FilePickerRemembersOnlyTheLastConfirmedFolderAcrossRestarts()
    {
        var pi = new Mock<IDalamudPluginInterface>();
        pi.Setup(p => p.GetPluginConfig()).Returns(new Configuration { Version = 13 });
        var store = new ConfigurationStore(pi.Object, Mock.Of<IPluginLog>());
        var panel = new Windows.NpcPanel(store, null!);
        Assert.Null(store.Value.NpcImportDirectory);
        var folder = root.CreateSubdirectory("Fichiers partagés").FullName;
        panel.SelectFile(true, [Path.Combine(folder, "A.mcdf")]);
        panel.SelectFile(false, [Path.Combine(root.FullName, "B.chara")]);
        panel.SelectFile(true, []);
        panel.SelectFile(true, [Path.Combine(folder, "C.chara")]);
        pi.Verify(p => p.SavePluginConfig(store.Value), Times.Once);
        var json = JsonConvert.SerializeObject(store.Value);
        Assert.DoesNotContain("A.mcdf", json);
        var restored = JsonConvert.DeserializeObject<Configuration>(json)!;
        restored.ValidateAndMigrate();
        Assert.Equal(folder, restored.NpcImportDirectory);
        panel.SelectFile(true, [Path.Combine(root.FullName, "D.mcdf")]);
        Assert.Equal(root.FullName, store.Value.NpcImportDirectory);
        pi.Verify(p => p.SavePluginConfig(store.Value), Times.Exactly(2));
    }

    [Fact]
    public void CharaKeepsPartialDataAndDecodesEquipmentAndWeapons()
    {
        var preset = new NpcPreset(Guid.NewGuid(), "Éloïse", NpcSource.Chara);
        var path = Path.Combine(root.FullName, "actor.chara");
        File.WriteAllText(path, """
            {"Race":"Miqote","Tribe":"KeeperOfTheMoon","Gender":"Feminine","Head":2,
             "FacialFeatures":"First, Third","Eyes":130,"EnableHighlights":true,
             "LeftRing":{"ModelBase":112,"ModelVariant":2,"DyeId":9,"DyeId2":10},
             "MainHand":{"ModelSet":123,"ModelBase":4,"ModelVariant":2}}
            """);
        Library.Import(preset, Base(), path, null, default);
        File.Delete(path);
        var restored = Library.Load(preset.Id, default);
        var c = new CustomizeData();
        restored.Customize!.CopyTo(c.Data);
        Assert.Equal(4, c.Race);
        Assert.Equal(8, c.Tribe);
        Assert.Equal(50, c.Height);
        Assert.Equal(5, c.Data[12]);
        Assert.True(c.Highlights);
        Assert.True(c.SmallIris);
        var ring = new EquipmentModelId { Value = restored.Equipment[(int)DrawDataContainer.EquipmentSlot.LFinger] };
        Assert.Equal(112, ring.Id);
        Assert.Equal(9, ring.Stain0);
        Assert.Equal(10, ring.Stain1);
        Assert.Equal(123, new WeaponModelId { Value = restored.Weapons[0] }.Id);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Race":999}""")]
    [InlineData("""{"Race":"Viera","Tribe":"Raen"}""")]
    [InlineData("""{"Height":200}""")]
    [InlineData("""{"ModelType":5,"Head":2}""")]
    public void RejectsUnsupportedChara(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.ThrowsAny<Exception>(() => CharaReader.Apply(Base(), doc.RootElement));
    }

    [Fact]
    public void SelfCopiesLoadedResourcesAndOwnsOnlyItsDirectory()
    {
        var preset = new NpcPreset(Guid.NewGuid(), "Merchant", NpcSource.Self);
        var source = Path.Combine(root.FullName, "source.tex");
        File.WriteAllText(source, "original");
        Library.Import(preset, Base(), "", new() { [source] = ["chara/a.tex", "chara/b.tex"] }, default);
        File.WriteAllText(source, "changed");
        var files = Library.Load(preset.Id, default).Files;
        Assert.Equal(files["chara/a.tex"], files["chara/b.tex"]);
        Assert.Equal("original", File.ReadAllText(files["chara/a.tex"]));
        Library.Remove(preset.Id);
        Assert.False(File.Exists(files["chara/a.tex"]));
        Assert.Equal("changed", File.ReadAllText(source));
    }

    [Fact]
    public void McdfReadsAcrossBlocksAndKeepsSwapsMetadataAndProfile()
    {
        var preset = new NpcPreset(Guid.NewGuid(), "Test", NpcSource.Mcdf);
        var bytes = Enumerable.Repeat((byte)42, 200_000).ToArray();
        Library.Import(preset, Base(), Mcdf(bytes, "chara/look.tex"), null, default);
        var look = Library.Load(preset.Id, default);
        Assert.Equal(bytes, File.ReadAllBytes(look.Files["chara/look.tex"]));
        Assert.Equal("chara/new.mdl", look.Swaps["chara/old.mdl"]);
        Assert.Equal("meta", look.Meta);
        Assert.Equal("{}", look.Profile);
        Assert.Equal("state", look.State);
    }

    [Theory]
    [InlineData("../bad.tex", false)]
    [InlineData("C:/bad.tex", false)]
    [InlineData("chara/bad.dll", false)]
    [InlineData("chara/bad.tex", true)]
    public void McdfErrorsLeaveNoPartialFiles(string gamePath, bool corrupt)
    {
        var preset = new NpcPreset(Guid.NewGuid(), "Test", NpcSource.Mcdf);
        var path = Mcdf(new byte[64], gamePath, corrupt);
        Assert.Throws<InvalidDataException>(() => Library.Import(preset, Base(), path, null, default));
        Assert.Empty(Directory.GetDirectories(root.FullName));
    }

    [Fact]
    public void OversizeBlockIsRejectedBeforeAllocation()
    {
        var path = Path.Combine(root.FullName, "bad.mcdf");
        using (var output = new BinaryWriter(File.Create(path)))
        {
            output.Write7BitEncodedInt(0);
            output.Write7BitEncodedInt(int.MaxValue);
        }
        var preset = new NpcPreset(Guid.NewGuid(), "Test", NpcSource.Mcdf);
        Assert.Throws<InvalidDataException>(() => Library.Import(preset, Base(), path, null, default));
        Assert.Empty(Directory.GetDirectories(root.FullName));
    }

    [Fact]
    public void CancelledImportDoesNotPublishAnything()
    {
        var preset = new NpcPreset(Guid.NewGuid(), "Test", NpcSource.Mcdf);
        var path = Mcdf(new byte[64], "chara/file.tex");
        Assert.Throws<OperationCanceledException>(() => Library.Import(preset, Base(), path, null, new CancellationToken(true)));
        Assert.Empty(Directory.GetDirectories(root.FullName));
    }

    private string Mcdf(byte[] bytes, string gamePath, bool corrupt = false)
    {
        var hash = corrupt ? new string('0', 40) : Convert.ToHexString(SHA1.HashData(bytes));
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Files = new[] { new { GamePaths = new[] { gamePath }, bytes.Length, Hash = hash } },
            FileSwaps = new[] { new { GamePaths = new[] { "chara/old.mdl" }, FileSwapPath = "chara/new.mdl" } },
            GlamourerData = "state",
            CustomizePlusData = Convert.ToBase64String(Encoding.UTF8.GetBytes("{}")),
            ManipulationData = "meta",
        });
        var path = Path.Combine(root.FullName, "look.mcdf");
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write7BitEncodedInt(2);
        writer.Write7BitEncodedInt(5);
        writer.Write("MCDF"u8);
        writer.Write((byte)1);
        var body = BitConverter.GetBytes(json.Length).Concat(json).Concat(bytes).ToArray();
        var block = new byte[LZ4Codec.MaximumOutputSize(body.Length)];
        var length = LZ4Codec.Encode(body, block);
        writer.Write7BitEncodedInt(3);
        writer.Write7BitEncodedInt(body.Length);
        writer.Write7BitEncodedInt(length);
        writer.Write(block.AsSpan(0, length));
        return path;
    }

    [Fact]
    public void LoopAndStopAreLocalToEachLiveActor()
    {
        var first = new NpcPlayback();
        var second = new NpcPlayback();
        first.Started(32, null, 0);
        second.Started(45, null, 0);
        first.SetLoop(true);
        Assert.False(second.Looping);
        Assert.True(first.CheckDue(1000));
        first.Reset();
        Assert.Equal(0, first.Emote);
        Assert.Null(first.Pose);
        Assert.False(first.Looping);
        Assert.False(first.CheckDue(2000));
        Assert.Equal(45, second.Emote);
    }

    [Fact]
    public void LoopPollsAreThrottledAndRestartOnlyAfterTheGuardInterval()
    {
        var playback = new NpcPlayback();
        playback.Started(17, null, 1000);
        playback.SetLoop(true);
        Assert.False(playback.CheckDue(1599));
        Assert.True(playback.CheckDue(1600));
        Assert.False(playback.CheckDue(1601));
        Assert.True(playback.CheckDue(1750));
        playback.Started(17, null, 1750);
        Assert.True(playback.Looping);
        Assert.False(playback.CheckDue(1900));
        Assert.True(playback.CheckDue(2350));
        playback.SetLoop(false);
        Assert.False(playback.CheckDue(8000));
        Assert.Equal(17, playback.Emote);
    }

    [Fact]
    public void PoseAndEmptySelectionCannotLoop()
    {
        var playback = new NpcPlayback();
        playback.SetLoop(true);
        Assert.False(playback.Looping);
        playback.Started(17, null, 1000);
        playback.SetLoop(true);
        playback.Started(0, 3, 1100);
        Assert.False(playback.Looping);
        playback.SetLoop(true);
        Assert.False(playback.Looping);
        Assert.Equal(3, playback.Pose);
        playback.Reset();
        Assert.Null(playback.Pose);
    }

    [Fact]
    public void SceneRefreshTargetsOnlyTheRequestedNpcIndices()
    {
        var pi = new Mock<IDalamudPluginInterface>();
        var redraw = new Mock<ICallGateSubscriber<int, int, object>>();
        pi.Setup(p => p.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5")).Returns(redraw.Object);
        var ipc = new NpcIpc(pi.Object, Mock.Of<IPluginLog>());
        Assert.False(ipc.Redraw(201));
        redraw.SetupGet(r => r.HasAction).Returns(true);
        Assert.False(ipc.Redraw(0));
        Assert.True(ipc.Redraw(201));
        Assert.True(ipc.Redraw(204));
        redraw.Verify(r => r.InvokeAction(201, 0), Times.Once);
        redraw.Verify(r => r.InvokeAction(204, 0), Times.Once);
        redraw.Verify(r => r.InvokeAction(It.IsAny<int>(), It.IsAny<int>()), Times.Exactly(2));
        pi.Verify(p => p.GetIpcSubscriber<int, object>("Penumbra.RedrawAll.V5"), Times.Never);
    }

    [Fact]
    public void NpcPlaybackUsesUntargetedSilentOptions()
    {
        var options = NpcActor.PlaybackOptions();
        Assert.True(options.DisableLogMessage);
        Assert.Equal(0UL, (ulong)options.TargetId);
        Assert.False(options.DisableSitDownAnimation);
    }

    [Fact]
    public void ReplayRechecksUnlockForTheCurrentCharacter()
    {
        var unlocked = true;
        bool IsUnlocked(uint id) => id == 148 && unlocked;
        Assert.True(NpcEmotes.CanPlay(148, null, IsUnlocked));
        unlocked = false;
        Assert.False(NpcEmotes.CanPlay(148, null, IsUnlocked));
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(65536, null, false)]
    [InlineData(1, 1, false)]
    [InlineData(0, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(0, 256, false)]
    [InlineData(0, 1, true)]
    public void PosesAndInvalidRequestsNeverQueryAnEmote(uint id, int? pose, bool expected) =>
        Assert.Equal(expected, NpcEmotes.CanPlay(id, pose, _ => throw new InvalidOperationException()));

    [Fact]
    public void MovementRejectsInvalidOrDistantCoordinates()
    {
        Assert.True(new NpcTransform(new Vector3(0, 100, 0), 0).Near(Vector3.Zero));
        Assert.False(new NpcTransform(new Vector3(0, 101, 0), 0).Near(Vector3.Zero));
        Assert.False(new NpcTransform(new Vector3(float.NaN), 0).Near(Vector3.Zero));
        Assert.False(new NpcTransform(Vector3.Zero, float.PositiveInfinity).Near(Vector3.Zero));
    }

    [Fact]
    public void DesignIsAppliedOnlyAtANonPlayerIndexWithBothAppearanceFlags()
    {
        var pi = new Mock<IDalamudPluginInterface>();
        var apply = new Mock<ICallGateSubscriber<Guid, int, uint, ulong, int>>();
        pi.Setup(p => p.GetIpcSubscriber<Guid, int, uint, ulong, int>("Glamourer.ApplyDesign")).Returns(apply.Object);
        apply.SetupGet(p => p.HasFunction).Returns(true);
        var ipc = new NpcIpc(pi.Object, Mock.Of<IPluginLog>());
        var id = Guid.NewGuid();
        Assert.Throws<NpcIpcException>(() => ipc.Apply(0, id, ""));
        ipc.Apply(200, id, "");
        apply.Verify(p => p.InvokeFunc(id, 200, 0, 7), Times.Once);
        apply.Verify(p => p.InvokeFunc(id, 0, 0, 7), Times.Never);
    }

    [Theory]
    [InlineData(0, 0, 0, null)]
    [InlineData(21, 0, 0, "CreateTemporaryCollection")]
    [InlineData(0, 10, 0, "AddTemporaryMod")]
    [InlineData(0, 0, 6, "AssignTemporaryCollection")]
    public void PenumbraUsesTypedCollectionIdAndReleasesOnlyOwnedCollections(int createCode,
        int addCode, int assignCode, string? failure)
    {
        var pi = new Mock<IDalamudPluginInterface>(MockBehavior.Strict);
        var id = Guid.NewGuid();
        var create = new Mock<ICallGateSubscriber<string, string, (int, Guid)>>();
        var add = new Mock<ICallGateSubscriber<string, Guid, Dictionary<string, string>, string, int, int>>();
        var assign = new Mock<ICallGateSubscriber<Guid, int, bool, int>>();
        var delete = new Mock<ICallGateSubscriber<Guid, int>>();
        pi.Setup(p => p.GetIpcSubscriber<string, string, (int, Guid)>("Penumbra.CreateTemporaryCollection.V6")).Returns(create.Object);
        pi.Setup(p => p.GetIpcSubscriber<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5")).Returns(add.Object);
        pi.Setup(p => p.GetIpcSubscriber<Guid, int, bool, int>("Penumbra.AssignTemporaryCollection.V5")).Returns(assign.Object);
        pi.Setup(p => p.GetIpcSubscriber<Guid, int>("Penumbra.DeleteTemporaryCollection.V5")).Returns(delete.Object);
        pi.Setup(p => p.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5"))
            .Returns(Mock.Of<ICallGateSubscriber<int, (bool, bool, (Guid, string))>>(s => s.HasFunction));
        pi.Setup(p => p.GetIpcSubscriber<bool>("Penumbra.GetEnabledState"))
            .Returns(Mock.Of<ICallGateSubscriber<bool>>(s => s.HasFunction && s.InvokeFunc()));
        create.SetupGet(s => s.HasFunction).Returns(true);
        add.SetupGet(s => s.HasFunction).Returns(true);
        assign.SetupGet(s => s.HasFunction).Returns(true);
        delete.SetupGet(s => s.HasFunction).Returns(true);
        create.Setup(s => s.InvokeFunc("Sidekick", "Sidekick NPC 200")).Returns((createCode, id));
        add.Setup(s => s.InvokeFunc("Sidekick NPC", id, It.IsAny<Dictionary<string, string>>(), "meta", 0)).Returns(addCode);
        assign.Setup(s => s.InvokeFunc(id, 200, false)).Returns(assignCode);
        var ipc = new NpcIpc(pi.Object, Mock.Of<IPluginLog>());
        var look = new NpcLook { Meta = "meta", Files = { ["chara/a.tex"] = "local.tex" } };
        if (failure == null)
            Assert.Equal(id, ipc.Attach(200, look));
        else
        {
            var error = Assert.Throws<NpcIpcException>(() => ipc.Attach(200, look));
            Assert.Contains(failure, error.Message);
            Assert.Contains((createCode + addCode + assignCode).ToString(), error.Message);
        }
        add.Verify(s => s.InvokeFunc("Sidekick NPC", id, It.Is<Dictionary<string, string>>(d => d["chara/a.tex"] == "local.tex"),
            "meta", 0), createCode == 0 ? Times.Once() : Times.Never());
        assign.Verify(s => s.InvokeFunc(id, 200, false), createCode == 0 && addCode == 0 ? Times.Once() : Times.Never());
        delete.Verify(s => s.InvokeFunc(id), addCode != 0 || assignCode != 0 ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void PlacementSurvivesGPoseButSessionChangeStillCancelsIt(bool logout, bool gpose)
    {
        var pi = new Mock<IDalamudPluginInterface>();
        var framework = new Mock<IFramework>();
        var client = new Mock<IClientState>();
        var state = new Mock<IPlayerState>();
        var objects = new Mock<IObjectTable>();
        var actor = new Mock<IPlayerCharacter>();
        var log = Mock.Of<IPluginLog>();
        pi.SetupGet(p => p.ConfigDirectory).Returns(root);
        var store = new ConfigurationStore(pi.Object, log);
        var preset = new NpcPreset(Guid.NewGuid(), "Test", NpcSource.Self);
        store.Value.Npcs.Add(preset);
        new NpcLibrary(Path.Combine(root.FullName, "Npcs")).Import(preset, Base(), "", null, default);
        var world = new RowRef<World>(null!, 21, Lumina.Data.Language.English);
        actor.SetupGet(p => p.HomeWorld).Returns(world);
        actor.SetupGet(p => p.CurrentWorld).Returns(world);
        actor.SetupGet(p => p.Address).Returns(1);
        actor.SetupGet(p => p.Name).Returns(new SeString(new TextPayload("Ann Example")));
        objects.SetupGet(p => p.LocalPlayer).Returns(actor.Object);
        client.SetupGet(p => p.IsLoggedIn).Returns(true);
        client.SetupGet(p => p.IsGPosing).Returns(gpose);
        client.SetupGet(p => p.TerritoryType).Returns(23);
        state.SetupGet(p => p.ContentId).Returns(7);
        state.SetupGet(p => p.IsLoaded).Returns(true);
        state.SetupGet(p => p.HomeWorld).Returns(world);
        state.SetupGet(p => p.CharacterName).Returns("Ann Example");
        using var controller = new NpcController(pi.Object, store, framework.Object, client.Object, state.Object, objects.Object,
            Mock.Of<ICondition>(), log, new NpcEmotes(Mock.Of<IDataManager>(), Mock.Of<IUnlockState>()));
        void Tick() => framework.Raise(f => f.Update += null, framework.Object);
        Tick();
        Assert.False(controller.Busy);
        controller.Place(preset);
        Tick();
        Assert.True(controller.Busy);
        Assert.Equal(preset.Id, controller.LoadingView?.Id);
        if (logout) client.Raise(c => c.Logout += null, 0, 0);
        else client.Raise(c => c.TerritoryChanged += null, 24u);
        Assert.Null(controller.LoadingView);
        Assert.True(SpinWait.SpinUntil(() => { Tick(); return !controller.Busy; }, 2000));
        Assert.Empty(controller.Views);
        Assert.Null(controller.Error);
        Assert.Single(store.Value.Npcs);
        controller.Dispose();
        framework.VerifyRemove(f => f.Update -= It.IsAny<IFramework.OnUpdateDelegate>(), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlacementCombinesToolsAndCommitsOnlyOnConfirmation(bool apply)
    {
        var original = new NpcTransform(new Vector3(1, 2, 3), 0.3f);
        var edit = new NpcPlacement(Guid.NewGuid(), original, NpcTool.Move);
        edit.Drag(original, -1, 0, new Vector3(1, 2, 3));
        edit.Tool = NpcTool.Rotate;
        edit.Drag(edit.Preview, 1, -1.7f);
        edit.Drag(edit.Preview, 0, 0.6f);
        edit.Drag(edit.Preview, 2, 0.2f);
        edit.Tool = NpcTool.Scale;
        edit.Drag(edit.Preview, 0, -0.4f);
        Assert.Equal(original, edit.Original);
        Assert.Equal(new Vector3(2, 4, 6), edit.Preview.Position);
        Assert.Equal(0.6f, edit.Preview.Pitch, 4);
        Assert.Equal(0.2f, edit.Preview.Roll, 4);
        Assert.Equal(-1.4f, edit.Preview.Rotation, 4);
        Assert.Equal(0.6f, edit.Preview.Scale, 4);
        var target = edit.Preview;
        edit.Finish(apply);
        edit.Drag(original, 1, 0);
        edit.Finish(!apply);
        Assert.True(edit.Finished);
        Assert.Equal(apply ? target : original, edit.Preview);
    }

    [Fact]
    public void PlacementBoundsScaleAndIgnoresInvalidCoordinates()
    {
        var edit = new NpcPlacement(Guid.NewGuid(), new NpcTransform(Vector3.Zero, 0), NpcTool.Scale);
        edit.Drag(edit.Preview, 0, 10);
        Assert.Equal(Relay.Protocol.MaxScale, edit.Preview.Scale);
        edit.Drag(edit.Preview, 2, -5);
        Assert.Equal(Relay.Protocol.MinScale, edit.Preview.Scale);
        edit.Tool = NpcTool.Move;
        edit.Drag(edit.Preview, 0, float.NaN);
        Assert.Equal(Vector3.Zero, edit.Preview.Position);
    }

    [Fact]
    public void SceneFieldsLeaveRoomForFiveActionsWithoutStretchingOnWideWindows()
    {
        var compact = Windows.NpcPanel.SceneFieldWidth(450, 24, 8, 17);
        Assert.Equal(450f, compact + 5 * (24 + 8));
        var normal = Windows.NpcPanel.SceneFieldWidth(680, 24, 8, 17);
        Assert.InRange(normal, compact, 680 - 5 * (24 + 8));
        Assert.Equal(normal, Windows.NpcPanel.SceneFieldWidth(1200, 24, 8, 17));
        Assert.Equal(2 * normal, Windows.NpcPanel.SceneFieldWidth(1600, 48, 16, 34));
        Assert.True(Windows.NpcPanel.SceneFieldWidth(120, 24, 8, 17) > 0);
    }

    [Fact]
    public void GizmoFollowsTheCenterWhileTiltingScalingAndMoving()
    {
        var original = new NpcTransform(new Vector3(1, 2, 3), 0);
        var edit = new NpcPlacement(Guid.NewGuid(), original, NpcTool.Rotate, new Vector3(1, 4, 3));
        Assert.Equal(new Vector3(1, 3, 3), edit.Center);
        edit.Drag(original, 0, MathF.PI / 3);
        edit.Drag(edit.Preview, 1, 0.3f);
        edit.Drag(edit.Preview, 2, MathF.PI / 2);
        edit.Applied = edit.Preview;
        var middle = edit.Applied.Position + edit.Applied.CenterOffset(1) + Vector3.Transform(Vector3.UnitY, edit.Applied.Orientation);
        Assert.True(Vector3.Distance(middle, edit.Center) < 0.00001f);
        edit.Tool = NpcTool.Move;
        edit.Drag(edit.Preview, 2, 5);
        edit.Tool = NpcTool.Scale;
        edit.Drag(edit.Preview, 1, 0.5f);
        edit.Applied = edit.Preview;
        Assert.Equal(new Vector3(1, 3.5f, 8), edit.Center);
        var axes = new NpcAxes(new Vector2(30, 0), new Vector2(0, -30), Vector2.Zero);
        Assert.Equal(new Vector3(2, 1, 0), axes.Plane(new Vector2(60, -30)));
    }

    public void Dispose() => root.Delete(true);
}
