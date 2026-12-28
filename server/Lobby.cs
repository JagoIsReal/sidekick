using Sidekick.Relay;

// Sessions use private, randomly generated IDs. Other clients only see ephemeral actor IDs.
internal sealed partial class Lobby : IDisposable
{
    private sealed record Guest(Scene Scene, long Seen);
    private readonly Dictionary<Guid, Guest> guests = [];
    private readonly Dictionary<Guid, FileStream> bundles = [];
    private readonly Lock gate = new();

    internal Reply? Sync(Guid session, Scene scene, long now)
    {
        lock (gate)
        {
            Expire(now);
            if (!scene.Valid || guests.Count >= Protocol.MaxPeers && !guests.ContainsKey(session)) return null;
            var ids = scene.Actors.Select(n => n.Id).ToHashSet();
            if (ids.Count != 0 && guests.Any(p => p.Key != session && p.Value.Scene.Actors.Any(n => ids.Contains(n.Id))))
                return null;
            guests[session] = new Guest(scene, now);
            Prune();
            var visible = guests.Where(p => p.Key != session && scene.Room != null && p.Value.Scene.Room == scene.Room)
                .SelectMany(p => p.Value.Scene.Actors)
                .Select(n => n with { Bundle = bundles.ContainsKey(n.Id), Pending = n.Bundle && !bundles.ContainsKey(n.Id) }).ToArray();
            var missing = scene.Actors.Where(n => n.Bundle && !bundles.ContainsKey(n.Id)).Select(n => n.Id).ToArray();
            return new Reply(new Scene(scene.Room, visible), guests.Count, missing);
        }
    }

    internal void Leave(Guid session)
    {
        lock (gate)
        {
            guests.Remove(session);
            Prune();
        }
    }

    internal void Expire(long now)
    {
        lock (gate)
        {
            foreach (var id in guests.Where(g => now - g.Value.Seen >= Protocol.LeaseMs).Select(g => g.Key).ToArray())
                guests.Remove(id);
            Prune();
        }
    }

    private void Prune()
    {
        if (bundles.Count == 0) return;
        var active = guests.Values.SelectMany(g => g.Scene.Actors).Where(n => n.Bundle).Select(n => n.Id).ToHashSet();
        foreach (var id in bundles.Keys.ToArray())
        {
            if (active.Contains(id)) continue;
            bundles[id].Dispose();
            bundles.Remove(id);
        }
    }

    private bool Owns(Guid session, Guid id) => guests.TryGetValue(session, out var guest)
        && guest.Scene.Actors.Any(n => n.Id == id && n.Bundle);

    public void Dispose()
    {
        lock (gate)
        {
            guests.Clear();
            Prune();
        }
    }
}
