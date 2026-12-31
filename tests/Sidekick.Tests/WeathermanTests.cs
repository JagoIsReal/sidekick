using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Moq;
using Sidekick.Appearance;
using Sidekick.Core;
using Sidekick.Locations;
using Sidekick.Mods;
using Sidekick.Status;

namespace Sidekick.Tests;

public sealed class WeathermanTests
{
    private static readonly LocationSnapshot Clear = new(100, 97, 0,
        Character: CharacterIdentity.FromName("Ann Example", 71), WeatherId: 1, Daytime: true, OnlineStatusId: 47);

    [Fact]
    public void ReadsOnlyTheDisplayedWeatherWhenOverriddenAndFollowsProviderReloads()
    {
        var fixture = new Fixture();
        fixture.Custom.SetupGet(x => x.HasFunction).Returns(false);
        Assert.Same(Clear, fixture.Reader.Read());
        fixture.Custom.SetupGet(x => x.HasFunction).Returns(true);
        fixture.Custom.Setup(x => x.InvokeFunc()).Returns(false);
        Assert.Same(Clear, fixture.Reader.Read());
        fixture.Displayed.Verify(x => x.InvokeFunc(), Times.Never);
        fixture.Custom.Setup(x => x.InvokeFunc()).Returns(true);
        Assert.Equal(Clear with { WeatherId = 7, WeatherFromWeatherman = true }, fixture.Reader.Read());
        fixture.Displayed.SetupGet(x => x.HasFunction).Returns(false);
        Assert.Same(Clear, fixture.Reader.Read());
        fixture.Displayed.SetupGet(x => x.HasFunction).Returns(true);
        fixture.Displayed.Setup(x => x.InvokeFunc()).Returns((byte)8);
        Assert.Equal(8u, fixture.Reader.Read()!.WeatherId);
        Assert.Same(Clear, fixture.Game.Read());
    }

    [Fact]
    public void TransitionsAndMissingCharactersNeverQueryWeatherman()
    {
        var fixture = new Fixture();
        fixture.Game.IsTransitioning = true;
        Assert.True(fixture.Reader.IsTransitioning);
        Assert.Null(fixture.Reader.Read());
        fixture.Game.IsTransitioning = false;
        fixture.Game.Current = null;
        Assert.Null(fixture.Reader.Read());
        fixture.Custom.Verify(x => x.InvokeFunc(), Times.Never);
        fixture.Displayed.Verify(x => x.InvokeFunc(), Times.Never);
    }

    [Fact]
    public void InvalidOrUnavailableOverridesFallBackToTheCurrentGameWeatherWithoutKeepingAStaleValue()
    {
        var fixture = new Fixture();
        fixture.Displayed.SetupSequence(x => x.InvokeFunc()).Returns((byte)7)
            .Throws(new InvalidOperationException()).Returns((byte)0).Returns(byte.MaxValue).Returns((byte)8);
        Assert.Equal(7u, fixture.Reader.Read()!.WeatherId);
        fixture.Game.Current = Clear with { WeatherId = 2 };
        for (var i = 0; i < 3; i++) Assert.Same(fixture.Game.Current, fixture.Reader.Read());
        Assert.Equal(8u, fixture.Reader.Read()!.WeatherId);
        fixture.Custom.Setup(x => x.InvokeFunc()).Throws(new InvalidOperationException());
        Assert.Same(fixture.Game.Current, fixture.Reader.Read());
    }

    [Fact]
    public void ForcedRainTriggersAllThreeModulesAndReturningToNativeWeatherStartsBothRemovalTimers()
    {
        var fixture = new Fixture();
        var api = new ModRuleTests.FakePenumbra();
        var appearance = new GlamourerRuleTests.FakeGlamourer { Character = Clear.Character };
        var framework = Mock.Of<IFramework>();
        var client = Mock.Of<IClientState>();
        var log = Mock.Of<IPluginLog>();
        var rain = new LocationCondition { WeatherIds = [7] };
        var mod = new ModLocationRule { Name = "Rain", Mods = ["test-mod"], Location = rain, ReleaseDelaySeconds = 120 };
        var glam = new GlamourerRule { Name = "Rain", ForceWetness = true, Conditions = rain, ReleaseDelaySeconds = 120 };
        var status = new StatusRule { Name = "Rain", Conditions = rain, TargetStatusId = 12 };
        using var mods = new ModRuleController(framework, log, fixture.Reader, api, new() { Enabled = true, Rules = [mod] });
        using var designs = new GlamourerRuleController(framework, client, fixture.Reader, appearance, log,
            new() { Enabled = true, Rules = [glam] }, new());
        var changes = new List<uint>();
        using var statuses = new StatusRuleController(framework, client, fixture.Reader, (snapshot, target) =>
        {
            changes.Add(target);
            return snapshot == fixture.Reader.Read();
        }, log, new() { Enabled = true, Rules = [status] }, new());
        void Poll(long now)
        {
            mods.Poll(now);
            designs.Poll(now);
            statuses.Poll(now);
        }

        fixture.Custom.Setup(x => x.InvokeFunc()).Returns(false);
        Poll(0);
        Poll(1000);
        Assert.Empty(api.Temporary);
        Assert.False(appearance.Wet);
        Assert.Empty(changes);
        fixture.Custom.Setup(x => x.InvokeFunc()).Returns(true);
        Poll(1500);
        Assert.Empty(changes);
        Poll(2500);
        Assert.Single(api.Temporary);
        Assert.True(appearance.Wet);
        Assert.Equal([12u], changes);
        Assert.False(statuses.Failed);
        fixture.Game.Current = Clear with { OnlineStatusId = 12 };
        fixture.Custom.Setup(x => x.InvokeFunc()).Returns(false);
        Poll(3000);
        Poll(4000);
        Poll(123500);
        Assert.Single(api.Temporary);
        Assert.True(appearance.Wet);
        Poll(124000);
        Assert.Empty(api.Temporary);
        Assert.False(appearance.Wet);
        Assert.Single(changes);
        Assert.False(statuses.Failed);
    }

    private sealed class GameReader : ILocationReader
    {
        public bool IsTransitioning { get; set; }
        internal LocationSnapshot? Current { get; set; } = Clear;
        public LocationSnapshot? Read() => IsTransitioning ? null : Current;
    }

    private sealed class Fixture
    {
        internal readonly GameReader Game = new();
        internal readonly Mock<ICallGateSubscriber<bool>> Custom = new();
        internal readonly Mock<ICallGateSubscriber<byte>> Displayed = new();
        internal readonly WeathermanLocationReader Reader;

        internal Fixture()
        {
            var plugin = new Mock<IDalamudPluginInterface>(MockBehavior.Strict);
            plugin.Setup(x => x.GetIpcSubscriber<bool>("Weatherman.IsWeatherCustom")).Returns(Custom.Object);
            plugin.Setup(x => x.GetIpcSubscriber<byte>("Weatherman.GetDisplayedWeather")).Returns(Displayed.Object);
            Custom.SetupGet(x => x.HasFunction).Returns(true);
            Custom.Setup(x => x.InvokeFunc()).Returns(true);
            Displayed.SetupGet(x => x.HasFunction).Returns(true);
            Displayed.Setup(x => x.InvokeFunc()).Returns((byte)7);
            Reader = new WeathermanLocationReader(Game, plugin.Object, Mock.Of<IPluginLog>());
        }
    }
}
