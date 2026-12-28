using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Sidekick.Localization;

namespace Sidekick.Npcs;

internal sealed class NpcIpcException(string message) : InvalidOperationException(message);

// Distinct from the equipment-only rules for the local player. Writes target only
// the temporary actor's verified object-table index, never a name or the local player.
internal sealed class NpcIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    private const ulong AppearanceOnce = 1 | 2 | 4;
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<int, (bool, bool, (Guid, string))> collection =
        pi.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5");

    internal Dictionary<string, HashSet<string>>? Capture(ushort index, NpcLook look)
    {
        var state = pi.GetIpcSubscriber<int, uint, (int, string)>("Glamourer.GetStateBase64");
        if (state.HasFunction && state.InvokeFunc(index, 0) is (0, { Length: > 0 } value))
            look.State = value;
        var active = pi.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        var profile = pi.GetIpcSubscriber<Guid, (int, string)>("CustomizePlus.Profile.GetByUniqueId");
        if (active.HasFunction && profile.HasFunction && active.InvokeFunc(index) is (0, Guid id)
            && profile.InvokeFunc(id) is (0, { Length: > 0 } json))
            look.Profile = json;

        var enabled = pi.GetIpcSubscriber<bool>("Penumbra.GetEnabledState");
        if (!enabled.HasFunction || !enabled.InvokeFunc()) return null;
        look.Meta = pi.GetIpcSubscriber<string>("Penumbra.GetPlayerMetaManipulations").InvokeFunc() ?? "";
        return pi.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>[]>("Penumbra.GetGameObjectResourcePaths.V5")
            .InvokeFunc([index]).FirstOrDefault();
    }

    internal Guid Attach(ushort index, NpcLook look)
    {
        // Dalamud converts foreign return types through JSON. An object request yields a
        // JObject, not the (PenumbraApiEc, Guid) tuple returned by Penumbra.
        var create = pi.GetIpcSubscriber<string, string, (int, Guid)>("Penumbra.CreateTemporaryCollection.V6");
        var add = pi.GetIpcSubscriber<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5");
        var assign = pi.GetIpcSubscriber<Guid, int, bool, int>("Penumbra.AssignTemporaryCollection.V5");
        var enabled = pi.GetIpcSubscriber<bool>("Penumbra.GetEnabledState");
        if (index == 0) throw new InvalidOperationException();
        if (!enabled.HasFunction || !create.HasFunction || !add.HasFunction || !assign.HasFunction || !collection.HasFunction ||
            !pi.GetIpcSubscriber<Guid, int>("Penumbra.DeleteTemporaryCollection.V5").HasFunction)
            throw new NpcIpcException(Strings.PenumbraUnavailableShort);
        if (!enabled.InvokeFunc()) throw new NpcIpcException(Strings.NpcPenumbraDisabled);

        var (code, id) = create.InvokeFunc("Sidekick", $"Sidekick NPC {index}");
        if (code != 0) throw Refused("CreateTemporaryCollection", code);
        if (id == Guid.Empty) throw new NpcIpcException(Strings.NpcCollectionMissing);
        try
        {
            var paths = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, file) in look.Files) paths[key] = file;
            code = add.InvokeFunc("Sidekick NPC", id, paths, look.Meta, 0);
            if (code != 0) throw Refused("AddTemporaryMod", code);
            code = assign.InvokeFunc(id, index, false);
            if (code != 0) throw Refused("AssignTemporaryCollection", code);
            return id;
        }
        catch
        {
            Release(id, null, null);
            throw;
        }
    }

    private NpcIpcException Refused(string operation, int code)
    {
        log.Warning("Penumbra {Operation} returned {Code} for a Sidekick NPC.", operation, code);
        return new NpcIpcException(string.Format(Strings.Culture, Strings.NpcPenumbraError, operation, code));
    }

    internal bool Effective(ushort index, Guid expected) =>
        collection.InvokeFunc(index) is (true, _, (var actual, _)) && actual == expected;

    internal void Apply(ushort index, Guid design, string state)
    {
        var apply = pi.GetIpcSubscriber<Guid, int, uint, ulong, int>("Glamourer.ApplyDesign");
        var restore = pi.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState");
        if (index == 0 || !(design != Guid.Empty
            ? apply.HasFunction && apply.InvokeFunc(design, index, 0, AppearanceOnce) is 0 or 1
            : restore.HasFunction && restore.InvokeFunc(state, index, 0, AppearanceOnce) is 0 or 1))
            throw new NpcIpcException(Strings.NpcGlamourerError);
    }

    internal bool Redraw(ushort index)
    {
        var redraw = pi.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5");
        if (index == 0 || !redraw.HasAction) return false;
        redraw.InvokeAction(index, 0);
        return true;
    }

    internal Guid? ApplyProfile(ushort index, string profile)
    {
        var set = pi.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter");
        return index != 0 && set.HasFunction && pi.GetIpcSubscriber<Guid, int>("CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId").HasFunction
            && set.InvokeFunc(index, profile) is (0, Guid id) ? id : null;
    }

    internal void Release(Guid? temporary, Guid? profile, ushort? appliedIndex)
    {
        if (profile is { } p)
            Clean(() => pi.GetIpcSubscriber<Guid, int>("CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId").InvokeFunc(p));
        if (appliedIndex is > 0)
            Clean(() => pi.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertState").InvokeFunc(appliedIndex.Value, 0, AppearanceOnce));
        if (temporary is { } c)
            Clean(() => pi.GetIpcSubscriber<Guid, int>("Penumbra.DeleteTemporaryCollection.V5").InvokeFunc(c));
    }

    private void Clean(Func<int> release)
    {
        try
        {
            if (release() is not (0 or 1)) log.Warning("NPC resource release was refused.");
        }
        catch (Exception ex) { log.Warning("NPC resource release failed ({Type}).", ex.GetType().Name); }
    }
}
