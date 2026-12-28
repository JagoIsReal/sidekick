using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Sidekick.Localization;
using Sidekick.Locations;

namespace Sidekick.Npcs;

internal sealed partial class NpcController : IDisposable
{
    private readonly ConfigurationStore store;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IPlayerState player;
    private readonly IObjectTable objects;
    private readonly ICondition condition;
    private readonly IPluginLog log;
    private readonly NpcLibrary library;
    private readonly NpcIpc ipc;
    private readonly NpcEmotes emotes;
    private bool refreshEmotes;
    private readonly List<NpcActor> actors = [];
    private readonly CancellationTokenSource lifetime = new();
    private NpcSession? session;
    private Action? request;
    private Task? work;
    private Action? commit;
    private Guid? importing;
    private Guid? loading;
    private bool disposed;

    internal NpcView[] Views { get; private set; } = [];
    internal NpcView? LoadingView { get; private set; }
    internal NpcPlacement? Placement { get; private set; }
    internal (uint Id, string Name)[] Emotes { get; private set; } = [];
    internal string? Error { get; private set; }
    internal bool Busy => work != null || request != null;
    internal Guid? Saved { get; private set; }

    internal NpcController(IDalamudPluginInterface pi, ConfigurationStore store, IFramework framework, IClientState client,
        IPlayerState player, IObjectTable objects, ICondition condition, IPluginLog log, NpcEmotes emotes,
        ILocationReader? location = null)
    {
        this.store = store;
        this.framework = framework;
        this.client = client;
        this.player = player;
        this.objects = objects;
        this.condition = condition;
        this.log = log;
        this.emotes = emotes;
        this.location = location;
        remoteRoot = Path.Combine(pi.ConfigDirectory.FullName, "Remote");
        ipc = new NpcIpc(pi, log);
        library = new NpcLibrary(Path.Combine(pi.ConfigDirectory.FullName, "Npcs"));
        framework.Update += Update;
        client.Login += ResumeRelay;
        client.Logout += Logout;
        client.TerritoryChanged += Changed;
        if (client.IsLoggedIn) ResumeRelay();
    }

    private NpcSession? Current()
    {
        if (!client.IsLoggedIn || !player.IsLoaded || player.ContentId == 0 || client.TerritoryType == 0 ||
            client.IsPvP || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]
            || !client.IsGPosing && (condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78]
                || condition[ConditionFlag.OccupiedInCutSceneEvent]) || condition[ConditionFlag.BoundByDuty]
            || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95] || condition[ConditionFlag.InCombat]
            || objects.LocalPlayer is not { Address: not 0 } local || local.HomeWorld.RowId != player.HomeWorld.RowId ||
            local.CurrentWorld.RowId == 0 || local.Name.TextValue != player.CharacterName)
            return null;
        return new NpcSession(player.ContentId, client.TerritoryType, local.CurrentWorld.RowId);
    }

    internal void Save(NpcPreset preset, string path)
    {
        if (Busy || !store.CanSave || !preset.Valid || !NpcPreset.HasAppearance(preset.Source, path)) return;
        Saved = null;
        request = () =>
        {
            var local = objects.LocalPlayer!;
            var look = NpcActor.Capture(local.Address);
            var resources = preset.Source == NpcSource.Self ? ipc.Capture(local.ObjectIndex, look) : null;
            var token = lifetime.Token;
            importing = preset.Id;
            work = Task.Run(() => library.Import(preset, look, path, resources, token), token);
            commit = () =>
            {
                store.Value.Npcs.Add(preset);
                store.Save();
                if (store.SaveFailed)
                {
                    store.Value.Npcs.Remove(preset);
                    library.Remove(preset.Id);
                }
                else Saved = preset.Id;
            };
        };
    }

    internal void Rename(NpcPreset preset, string name)
    {
        var index = store.Value.Npcs.IndexOf(preset);
        if (!store.CanSave || index < 0 || !NpcPreset.ValidName(name)) return;
        store.Value.Npcs[index] = preset with { Name = name };
        store.Save();
        if (store.SaveFailed) store.Value.Npcs[index] = preset;
    }

    internal void Delete(NpcPreset preset)
    {
        if (Busy || !store.CanSave || actors.Any(a => a.Id == preset.Id) || !store.Value.Npcs.Remove(preset)) return;
        store.Save();
        if (store.SaveFailed) store.Value.Npcs.Add(preset);
        else
        {
            Error = null;
            work = Task.Run(() => library.Remove(preset.Id));
        }
    }

    internal void Place(NpcPreset preset)
    {
        if (Busy || actors.Any(a => a.Id == preset.Id)) return;
        request = () =>
        {
            var token = lifetime.Token;
            var load = Task.Run(() => library.Load(preset.Id, token), token);
            work = load;
            loading = preset.Id;
            var local = objects.LocalPlayer!;
            var at = new NpcTransform(local.Position, local.Rotation);
            LoadingView = new NpcView(preset.Id, at, null, 0, false, false);
            commit = () =>
            {
                if (loading != preset.Id || !store.Value.Npcs.Any(n => n.Id == preset.Id)) return;
                var actor = new NpcActor(preset, load.GetAwaiter().GetResult(), objects, ipc);
                if (actor.TrySpawn(objects.LocalPlayer!.Address, at)) actors.Add(actor);
                else Error = Strings.NpcSlotsFull;
            };
        };
    }

    internal void MoveHere(NpcView view)
    {
        request = () =>
        {
            var local = objects.LocalPlayer!;
            var transform = new NpcTransform(local.Position, local.Rotation, view.Transform.Scale);
            actors.Find(a => a.Id == view.Id)?.Move(transform, local.Position);
        };
    }

    internal void EditPlacement(NpcView view, NpcTool tool)
    {
        if (!view.Ready || Busy) return;
        if (Placement == null) Placement = new NpcPlacement(view.Id, view.Transform, tool, view.Label);
        else if (Placement.Id == view.Id) Placement.Tool = tool;
    }

    private void ApplyPlacement()
    {
        if (Placement is not { } edit) return;
        if (actors.Find(a => a.Id == edit.Id) is not { } actor)
        {
            Placement = null;
            return;
        }
        if (!actor.Ready) return;
        var origin = objects.LocalPlayer!.Position;
        if (edit.Preview != edit.Applied)
        {
            var target = edit.Preview;
            if (target != edit.Original && !target.Near(origin))
            {
                Error = Strings.NpcDistanceError;
                if (!edit.Finished) return;
                target = edit.Original;
            }
            actor.Move(target, target == edit.Original ? target.Position : origin);
            edit.Applied = target;
            if (Error == Strings.NpcDistanceError && target == edit.Preview) Error = null;
        }
        if (edit.Finished) Placement = null;
    }

    internal void RefreshEmotes() => refreshEmotes = true;

    internal void Play(Guid id, uint emote, int? pose) => request = () =>
    {
        if (actors.Find(a => a.Id == id) is not { Ready: true } actor || !Start(actor, emote, pose))
            Error = Strings.NpcAnimationError;
        else actor.ActionVersion++;
    };

    private bool Start(NpcActor actor, uint emote, int? pose)
    {
        if (!NpcEmotes.CanPlay(emote, pose, emotes.Unlocked) || !actor.Play((ushort)emote, pose)) return false;
        actor.Playback.Started((ushort)emote, pose, Environment.TickCount64);
        return true;
    }

    internal void ResetAnimation(Guid id) => request = () =>
    {
        if (actors.Find(a => a.Id == id) is not { } actor || !actor.ResetAnimation()) Error = Strings.NpcAnimationError;
        else actor.ActionVersion++;
    };

    internal void SetLoop(Guid id, bool enabled) => request = () =>
        actors.Find(a => a.Id == id)?.Playback.SetLoop(enabled);

    internal void RefreshScene() => request = () =>
    {
        var now = Environment.TickCount64;
        foreach (var actor in actors.Concat(replicas.Values.Select(r => r.Actor)))
        {
            try { actor.Refresh(now); }
            catch (Exception ex) { Fail(ex, Strings.NpcRefreshError); }
        }
    };

    internal void Dismiss(Guid? id = null) => request = () =>
    {
        if (id == null || loading == id) { loading = null; LoadingView = null; }
        foreach (var actor in actors.Where(a => id == null || id == a.Id).ToArray()) Remove(actor);
    };

    private void Update(IFramework _)
    {
        if (disposed || !Busy && actors.Count == 0 && relay == null && !changeConnection) return;
        try
        {
            if (changeConnection) SwitchRelay();
            if (!Busy && actors.Count == 0 && RemoteViews.Length == 0 && Environment.TickCount64 < nextSync) return;
            var current = Current();
            if (current == null || session != null && session != current)
            {
                if (request != null || loading != null || actors.Count != 0) Error = Strings.NpcUnavailable;
                Clear();
            }
            session = current;
            if (request is { } action)
            {
                request = null;
                Error = null;
                action();
            }
            // Finish on a later update. A transition can invalidate even a cached placement.
            else if (work is { IsCompleted: true } completed)
            {
                var finish = commit;
                work = null;
                commit = null;
                try
                {
                    completed.GetAwaiter().GetResult();
                    finish?.Invoke();
                }
                catch (Exception ex) { Fail(ex, Strings.NpcFileError); }
                finally { loading = importing = null; LoadingView = null; }
            }

            try { ApplyPlacement(); }
            catch (Exception ex)
            {
                if (actors.Find(a => a.Id == Placement?.Id) is { } invalid) Remove(invalid);
                Placement = null;
                Fail(ex, Strings.NpcActorError);
            }
            var now = Environment.TickCount64;
            var views = actors.Count == 0 ? [] : new NpcView[actors.Count];
            var count = 0;
            for (var i = actors.Count - 1; i >= 0; i--)
            {
                var actor = actors[i];
                try
                {
                    if (actor.NeedsReplay(now) && !Start(actor, actor.Playback.Emote, null))
                    {
                        actor.Playback.SetLoop(false);
                        Error = Strings.NpcAnimationError;
                    }
                    var view = actor.Tick(now, client.IsGPosing);
                    views[count++] = view;
                }
                catch (Exception ex)
                {
                    Remove(actor);
                    Fail(ex, Strings.NpcActorError);
                }
            }
            Views = count == views.Length ? views : views[..count];
            if (refreshEmotes && count > 0)
            {
                refreshEmotes = false;
                try { Emotes = emotes.Read(); }
                catch (Exception ex)
                {
                    Emotes = [];
                    Fail(ex, Strings.NpcAnimationError);
                }
            }
            if (relay != null)
            {
                try { SyncScene(current, now); }
                catch (Exception ex)
                {
                    DropReplicas();
                    relay.Publish(Relay.Scene.Empty, []);
                    Fail(ex, Strings.RelaySceneError);
                }
            }
            if (actors.Count == 0 && loading == null && RemoteViews.Length == 0) session = null;
        }
        catch (Exception ex)
        {
            Clear();
            Fail(ex, Strings.NpcActorError);
        }
    }

    private void Fail(Exception ex, string fallback)
    {
        Error = ex is NpcIpcException ? ex.Message : fallback;
        log.Warning("Sidekick NPC operation failed ({Type}, {Method}).", ex.GetType().Name, ex.TargetSite?.Name ?? "");
    }

    private void Remove(NpcActor actor)
    {
        if (Placement?.Id == actor.Id) Placement = null;
        actors.Remove(actor);
        try { actor.Remove(); }
        catch (Exception ex) { Fail(ex, Strings.NpcActorError); }
    }

    private void Logout(int type, int code)
    {
        Clear();
        QueueRelay(null);
        SwitchRelay();
    }
    private void Changed(uint territory) => Clear();

    private void Clear()
    {
        DropReplicas();
        relay?.Publish(Relay.Scene.Empty, []);
        Placement = null;
        LoadingView = null;
        loading = null;
        request = null;
        session = null;
        while (actors.Count > 0) Remove(actors[^1]);
        Views = [];
        Emotes = [];
        refreshEmotes = false;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        framework.Update -= Update;
        client.Login -= ResumeRelay;
        client.Logout -= Logout;
        client.TerritoryChanged -= Changed;
        Logout(0, 0);
        lifetime.Cancel();
        try
        {
            work?.GetAwaiter().GetResult();
            if (importing is { } id) library.Remove(id);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex, Strings.NpcFileError); }
        lifetime.Dispose();
    }
}
