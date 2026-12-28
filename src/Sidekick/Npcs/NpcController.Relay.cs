using System.Numerics;
using Sidekick.Localization;
using Sidekick.Locations;
using Sidekick.Relay;

namespace Sidekick.Npcs;

internal sealed partial class NpcController
{
    private sealed class Replica(NpcActor actor, SceneNpc data, bool modded)
    {
        internal readonly NpcActor Actor = actor;
        internal readonly bool Modded = modded;
        internal SceneNpc Data = data;
        internal int? Played;
        internal bool Loop;
        internal int Redraw = data.Redraw;
        internal long NextRedraw;
        internal NpcTransform? Position;
    }

    private readonly string remoteRoot;
    private readonly ILocationReader? location;
    private readonly Dictionary<Guid, Replica> replicas = [];
    private readonly List<NpcView> waiting = [];
    private readonly HashSet<Guid> failedRemote = [];
    private readonly HashSet<Guid> failedMods = [];
    private readonly List<Task> closing = [];
    private RelayAddress? nextRelay;
    private bool changeConnection;
    private RelayClient? relay;
    private readonly RelayRetry retry = new();
    private long nextSync;
    private long clearedAt;

    internal RelayClient? RelayConnection => relay;
    internal NpcView[] RemoteViews { get; private set; } = [];

    internal void Connect(RelayAddress? address)
    {
        if (store.Value.ActiveRelayId != address?.Id)
        {
            store.Value.ActiveRelayId = address?.Id;
            store.Save();
        }
        QueueRelay(address);
    }

    private void ResumeRelay()
    {
        if (store.Value.ActiveRelayId is { } id && store.Value.Relays.Find(r => r.Id == id) is { } address)
            QueueRelay(address);
    }

    private void QueueRelay(RelayAddress? address)
    {
        retry.Reset();
        nextRelay = address;
        changeConnection = true;
    }

    private void SwitchRelay()
    {
        changeConnection = false;
        DropReplicas();
        closing.RemoveAll(t => t.IsCompleted);
        if (relay != null) closing.Add(relay.CloseAsync());
        relay = nextRelay == null ? null : new RelayClient(nextRelay, remoteRoot);
        nextSync = 0;
        if (disposed && closing.Count != 0) Task.WaitAll(closing.ToArray(), 1500);
    }

    internal static Room RoomFor(LocationSnapshot place)
    {
        var inside = place.Indoors == true;
        return new Room(place.WorldId, place.TerritoryId, place.PublicInstanceId, place.HousingDistrictId,
            place.Ward, inside ? place.Plot : null, inside ? place.Room : null, place.Division, inside);
    }

    private void SyncScene(NpcSession? current, long now)
    {
        if (relay == null) return;
        if (relay.Status is RelayStatus.Failed or RelayStatus.Denied or RelayStatus.PasswordRequired)
        {
            if (replicas.Count > 0 || waiting.Count > 0) DropReplicas();
            _ = relay.CloseAsync();
            if (relay.Status != RelayStatus.Failed && store.Value.ActiveRelayId == relay.Address.Id)
            {
                store.Value.ActiveRelayId = null;
                store.Save();
            }
            nextSync = now + 500;
            if (relay.Status == RelayStatus.Failed && client.IsLoggedIn && retry.Due(now)) SwitchRelay();
            return;
        }
        if (relay.Status == RelayStatus.Connected) retry.Reset();
        if (now >= nextSync)
        {
            nextSync = now + 150;
            var place = current != null ? location?.Read() : null;
            if (place == null || current?.World != place.WorldId || current?.Territory != place.TerritoryId)
            {
                relay.Publish(Scene.Empty, []);
                DropReplicas();
                return;
            }

            var room = RoomFor(place);
            var published = new List<SceneNpc>();
            var packages = new Dictionary<Guid, NpcLook>();
            foreach (var actor in actors)
            {
                var view = Views.FirstOrDefault(v => v.Id == actor.Id);
                if (!view.Ready && !actor.Refreshing && !(client.IsGPosing && actor.Ready)) continue;
                if (store.Value.Npcs.Find(p => p.Id == actor.Id) is not { } preset) continue;
                var transform = Placement is { } edit && edit.Id == actor.Id ? edit.Original : view.Transform;
                var p = transform.Position;
                var package = actor.Package;
                var share = relay.Address.Mods && (package.NeedsCollection || package.State.Length != 0 || package.Profile.Length != 0);
                var item = new SceneNpc(actor.NetworkId, preset.Name, p.X, p.Y, p.Z, transform.Rotation,
                    actor.ExportAppearance(), view.Emote, view.Pose, view.Looping, actor.ActionVersion, share, actor.RedrawVersion,
                    transform.Scale, Pitch: transform.Pitch, Roll: transform.Roll);
                if (!item.Valid) continue;
                published.Add(item);
                if (share) packages[item.Id] = package;
            }
            relay.Publish(new Scene(room, published.ToArray()), packages);
            var response = relay.Latest;
            if (response == null || response.Received <= clearedAt || response.Reply.Scene.Room != room)
            {
                DropReplicas();
                return;
            }
            Reconcile(response.Reply.Scene.Actors, relay);
        }

        if (replicas.Count == 0 && waiting.Count == 0) { RemoteViews = []; return; }
        var snapshots = new List<NpcView>(replicas.Count + waiting.Count);
        foreach (var view in waiting)
            snapshots.Add(view with { Download = relay.Progress(view.Id) });
        foreach (var (id, replica) in replicas.ToArray())
        {
            try
            {
                var actor = replica.Actor;
                var view = actor.Tick(now, client.IsGPosing);
                if (view.Ready)
                {
                    var changed = replica.Played != replica.Data.Action;
                    if (changed)
                    {
                        var command = replica.Data;
                        actor.Playback.SetLoop(false);
                        if (command.Emote == 0 && command.Pose == null)
                        {
                            if (replica.Played != null) actor.ResetAnimation();
                        }
                        else if (!Start(actor, command.Emote, command.Pose)) Error = Strings.NpcAnimationError;
                        replica.Played = command.Action;
                    }
                    if (changed || replica.Loop != replica.Data.Loop)
                    {
                        replica.Loop = replica.Data.Loop;
                        actor.Playback.SetLoop(replica.Loop && actor.Playback.Emote == replica.Data.Emote);
                    }
                    if (actor.NeedsReplay(now) && !Start(actor, actor.Playback.Emote, null))
                        actor.Playback.SetLoop(false);
                    if (replica.Redraw != replica.Data.Redraw && now >= replica.NextRedraw)
                    {
                        replica.Redraw = replica.Data.Redraw;
                        replica.NextRedraw = now + 2000;
                        actor.Refresh(now);
                    }
                }
                snapshots.Add(view with { RemoteName = replica.Data.Name });
            }
            catch (Exception ex) { RejectRemote(id, replica.Modded, ex); }
        }
        RemoteViews = snapshots.ToArray();
    }

    private void Reconcile(SceneNpc[] incoming, RelayClient connection)
    {
        var local = objects.LocalPlayer!;
        var origin = local.Position;
        waiting.Clear();
        static NpcTransform Target(SceneNpc n) => new(new Vector3(n.X, n.Y, n.Z), n.Rotation, n.Scale, n.Pitch, n.Roll);
        var desired = incoming.Where(n => Target(n).Near(origin)).ToDictionary(n => n.Id);
        failedRemote.RemoveWhere(id => !desired.ContainsKey(id));
        failedMods.RemoveWhere(id => !desired.ContainsKey(id));
        foreach (var id in replicas.Keys.ToArray())
            if (!desired.ContainsKey(id)) RemoveReplica(id);

        // Keep updating existing actors when the game runs out of slots. Retry on the next sync.
        var slotsFull = false;
        foreach (var (id, data) in desired)
        {
            if (failedRemote.Contains(id)) continue;
            var bundle = data.Bundle && !failedMods.Contains(id) ? connection.Downloaded(id) : null;
            try
            {
                var target = Target(data);
                if (connection.Address.Mods && (data.Pending || data.Bundle) && bundle == null
                    && !failedMods.Contains(id) && !connection.Failed(id))
                {
                    RemoveReplica(id);
                    waiting.Add(new NpcView(id, target, null, 0, false, false, RemoteName: data.Name));
                    continue;
                }
                if (replicas.TryGetValue(id, out var existing) && existing.Modded != (bundle != null))
                    RemoveReplica(id);
                if (!replicas.TryGetValue(id, out var replica))
                {
                    if (slotsFull) continue;
                    var preset = new NpcPreset(Guid.NewGuid(), data.Name, NpcSource.Self);
                    var actor = new NpcActor(preset, bundle ?? RelayBundle.Native(data.Look), objects, ipc);
                    if (!actor.TrySpawn(local.Address, target))
                    {
                        slotsFull = true;
                        continue;
                    }
                    replicas.Add(id, replica = new Replica(actor, data, bundle != null) { Position = target });
                }
                replica.Data = data;
                if (replica.Actor.Ready && replica.Position != target)
                {
                    replica.Actor.Move(target, origin);
                    replica.Position = target;
                }
            }
            catch (Exception ex) { RejectRemote(id, bundle != null, ex); }
        }
    }

    private void RejectRemote(Guid id, bool modded, Exception ex)
    {
        if (modded) failedMods.Add(id);
        else failedRemote.Add(id);
        RemoveReplica(id);
        Fail(ex, Strings.RelaySceneError);
    }

    private void RemoveReplica(Guid id)
    {
        if (!replicas.Remove(id, out var replica)) return;
        try { replica.Actor.Remove(); }
        catch (Exception ex) { Fail(ex, Strings.RelaySceneError); }
    }

    private void DropReplicas()
    {
        clearedAt = Environment.TickCount64;
        foreach (var id in replicas.Keys.ToArray()) RemoveReplica(id);
        failedMods.Clear();
        failedRemote.Clear();
        waiting.Clear();
        RemoteViews = [];
    }
}
