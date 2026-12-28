using System.Numerics;
using System.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Sidekick.Localization;
using Sidekick.Relay;

namespace Sidekick.Npcs;

// Framework thread only. A ClientObjectManager slot and an object-table index
// are different identifiers. Reacquire the slot and verify ownership before use.
internal sealed unsafe class NpcActor(NpcPreset preset, NpcLook look, IObjectTable objects, NpcIpc ipc)
{
    private enum Stage { Collection, Draw, Appearance, Redraw, Ready, EnableAfterRefresh, Refresh }
    private readonly string identifier = "Sidekick " + RandomName();
    private readonly bool playerKind = look.NeedsCollection || look.Profile.Length != 0 ||
        look.State.Length != 0 || preset.Source == NpcSource.Design;
    private long deadline = Environment.TickCount64 + 20000;
    private ushort? slot;
    private ushort? index;
    private Guid? collection;
    private Guid? profile;
    private bool applied;
    private Stage stage;
    private long waitUntil;
    private long missingSince;
    private float scale = 1;
    private float pitch;
    private float roll;
    private float halfHeight;
    private bool tilted;
    private byte[] signature = [];

    internal Guid Id => preset.Id;
    internal Guid NetworkId { get; } = Guid.NewGuid();
    internal int ActionVersion { get; set; }
    internal int RedrawVersion { get; private set; }
    internal bool Refreshing => stage is Stage.Refresh or Stage.EnableAfterRefresh;
    internal NpcLook Package => look;
    private Relay.Appearance? appearance;
    internal Relay.Appearance ExportAppearance()
    {
        if (appearance != null) return appearance;
        var current = Capture((nint)Require());
        for (var i = 0; i < current.Equipment.Length; i++)
            current.Equipment[i] &= Relay.Appearance.EquipmentMask;
        return appearance = new Relay.Appearance(current.Customize!, current.Equipment, current.Weapons,
            current.HatHidden, current.WeaponsHidden, current.Visor);
    }
    internal bool Ready => stage == Stage.Ready;
    internal NpcPlayback Playback { get; } = new();

    private static string RandomName()
    {
        Span<char> suffix = stackalloc char[10];
        for (var i = 0; i < suffix.Length; i++)
            suffix[i] = (char)((i == 0 ? 'A' : 'a') + Random.Shared.Next(26));
        return new string(suffix);
    }

    internal static NpcLook Capture(nint address)
    {
        var c = (Character*)address;
        var result = new NpcLook
        {
            Customize = c->DrawData.CustomizeData.Data.ToArray(),
            HatHidden = c->DrawData.IsHatHidden,
            WeaponsHidden = c->DrawData.IsWeaponHidden,
            Visor = c->DrawData.IsVisorToggled,
        };
        for (var i = 0; i < result.Equipment.Length; i++)
            result.Equipment[i] = c->DrawData.Equipment((DrawDataContainer.EquipmentSlot)i).Value;
        for (var i = 0; i < result.Weapons.Length; i++)
            result.Weapons[i] = c->DrawData.Weapon((DrawDataContainer.WeaponSlot)i).ModelId.Value;
        result.Validate();
        return result;
    }

    internal bool TrySpawn(nint localAddress, NpcTransform? target = null)
    {
        var manager = ClientObjectManager.Instance();
        var local = (Character*)localAddress;
        if (manager == null || local == null) throw new InvalidOperationException();
        var transform = target ?? new NpcTransform(local->Position, local->Rotation);
        if (!transform.Near(local->Position)) throw new InvalidOperationException();
        // Leave slot zero and every existing allocation alone.
        ushort free = 1;
        while (free < manager->BattleCharas.Length && manager->GetObjectByIndex(free) != null) free++;
        if (free >= manager->BattleCharas.Length) return false;
        var allocated = manager->CreateBattleCharacter(free);
        if (allocated >= manager->BattleCharas.Length) throw new InvalidOperationException();
        var c = manager->GetObjectByIndex((ushort)allocated);
        if (c == null || c == local) throw new InvalidOperationException();
        try
        {
            c->CharacterSetup.SetupBNpc(0, 0);
            c->ObjectKind = playerKind ? ObjectKind.Pc : ObjectKind.BattleNpc;
            c->SubKind = (byte)BattleNpcSubKind.Player;
            c->TargetableStatus &= ~ObjectTargetableFlags.IsTargetable;
            c->HomeWorld = local->HomeWorld;
            c->CurrentWorld = local->CurrentWorld;
            c->Scale = scale = transform.Scale;
            pitch = transform.Pitch;
            roll = transform.Roll;
            c->SetName(identifier);
            signature = Encoding.ASCII.GetBytes(identifier + "\0");
            if (!c->Name.StartsWith(signature)) throw new InvalidOperationException();
            c->SetPosition(transform.Position.X, transform.Position.Y, transform.Position.Z);
            c->SetRotation(transform.Rotation);
            look.Customize!.CopyTo(c->DrawData.CustomizeData.Data);
            for (var i = 0; i < look.Equipment.Length; i++)
                c->DrawData.Equipment((DrawDataContainer.EquipmentSlot)i) = new EquipmentModelId { Value = look.Equipment[i] };
            for (var i = 0; i < look.Weapons.Length; i++)
            {
                var weapon = new WeaponModelId { Value = look.Weapons[i] };
                var hand = (DrawDataContainer.WeaponSlot)i;
                c->DrawData.Weapon(hand).ModelId = weapon;
                if (weapon.Id != 0) c->DrawData.LoadWeapon(hand, weapon, 0, 0, 0, 0, false);
            }
            c->DrawData.HideHeadgear(0, look.HatHidden);
            c->DrawData.HideWeapons(look.WeaponsHidden);
            c->DrawData.SetVisor(look.Visor);
            slot = (ushort)allocated;
            return true;
        }
        catch
        {
            manager->DeleteObjectByIndex((ushort)allocated, 0);
            throw;
        }
    }

    private Character* Find()
    {
        var manager = ClientObjectManager.Instance();
        if (slot is not { } s || manager == null) return null;
        var c = manager->GetObjectByIndex(s);
        if (c == null || c->ObjectKind != (playerKind ? ObjectKind.Pc : ObjectKind.BattleNpc)
            || !c->Name.StartsWith(signature) || (nint)c == objects.LocalPlayer?.Address) return null;
        return c;
    }

    private Character* Require()
    {
        var c = Find();
        if (c == null || index is not > 0 || objects.GetObjectAddress(index.Value) != (nint)c)
            throw new InvalidOperationException();
        return c;
    }

    internal NpcView Tick(long now, bool inGPose)
    {
        if (Ready) return Snapshot(Require(), now, inGPose);
        if (now >= deadline) throw new TimeoutException();
        var c = Find();
        if (c == null) throw new InvalidOperationException();
        if (index == null)
        {
            // The object table may not have published a freshly allocated slot yet.
            var candidate = objects.CreateObjectReference((nint)c)?.ObjectIndex;
            if (candidate is not > 0 || objects.GetObjectAddress(candidate.Value) != (nint)c)
                return new NpcView(Id, new NpcTransform(c->Position, c->Rotation, scale, pitch, roll), null, 0, false, false);
            index = candidate;
        }
        var i = index.Value;
        c = Require();
        switch (stage)
        {
            case Stage.Collection:
                if (look.NeedsCollection)
                    collection = ipc.Attach(i, look);
                stage = Stage.Draw;
                break;
            case Stage.Draw:
                if (collection is { } id && !ipc.Effective(i, id)) break;
                c = Require();
                if (!c->IsReadyToDraw()) break;
                c->EnableDraw();
                stage = Stage.Appearance;
                waitUntil = now + 700;
                break;
            case Stage.Appearance:
                if (now < waitUntil || c->DrawObject == null) break;
                if (look.State.Length > 0 || preset.Source == NpcSource.Design)
                {
                    ipc.Apply(i, preset.DesignId, look.State);
                    applied = true;
                    Require();
                    ipc.Redraw(i);
                    waitUntil = now + 500;
                }
                stage = Stage.Redraw;
                break;
            case Stage.Redraw:
                if (now < waitUntil || c->DrawObject == null) break;
                if (look.Profile.Length > 0) profile = ipc.ApplyProfile(i, look.Profile);
                stage = Stage.Ready;
                break;
            case Stage.EnableAfterRefresh:
                if (now < waitUntil || !c->IsReadyToDraw()) break;
                c->EnableDraw();
                stage = Stage.Refresh;
                break;
            case Stage.Refresh:
                if (now >= waitUntil && c->DrawObject != null) stage = Stage.Ready;
                break;
        }

        c = Require();
        if (Ready && scale != 1) SetScale(c, scale);
        return Snapshot(c, now, inGPose);
    }

    private NpcView Snapshot(Character* c, long now, bool inGPose)
    {
        Vector3? label = null;
        var transform = new NpcTransform(c->Position, c->Rotation, scale, pitch, roll);
        var poses = 0;
        if (Ready && c->DrawObject != null)
        {
            missingSince = 0;
            FFXIVClientStructs.FFXIV.Common.Math.Vector3 head;
            c->GetNamePlateWorldPosition(&head);
            label = new Vector3(head.X, head.Y, head.Z);
            if (halfHeight == 0)
            {
                var height = (head.Y - c->Position.Y) / scale;
                halfHeight = height is > 0.3f and < 5f ? height * 0.5f : 0.9f;
            }
            if (transform.Tilted || tilted)
            {
                var offset = transform.CenterOffset(halfHeight * scale);
                if (Vector3.DistanceSquared(c->DrawOffset, offset) > 0.000001f)
                    c->SetDrawOffset(offset.X, offset.Y, offset.Z);
                if (c->DrawObject != null) c->DrawObject->Rotation = transform.Orientation;
                tilted = transform.Tilted;
                label = transform.Position + Vector3.UnitY * (2 * halfHeight * scale);
            }
            poses = PoseCount(c);
        }
        else if (Ready && !inGPose)
        {
            if (missingSince == 0) missingSince = now;
            if (now - missingSince > 5000) throw new TimeoutException();
        }
        else missingSince = 0;
        return new NpcView(Id, transform, label, poses, label.HasValue,
            look.Profile.Length > 0 && profile == null, Playback.Emote, Playback.Pose, Playback.Looping,
            ModelVisible: c->DrawObject != null && c->DrawObject->IsVisible);
    }

    internal void Refresh(long now)
    {
        if (!Ready) return;
        var c = Require();
        if (c->DrawObject == null) return;
        // Keep the existing object, collection, profile and transform. An unmodded
        // actor can also be redrawn when Penumbra is not installed.
        if (ipc.Redraw(index!.Value))
        {
            stage = Stage.Refresh;
            waitUntil = now + 500;
        }
        else
        {
            Require()->DisableDraw();
            stage = Stage.EnableAfterRefresh;
            waitUntil = now + 1;
        }
        deadline = now + 20000;
        RedrawVersion++;
    }

    internal bool NeedsReplay(long now)
    {
        if (!Ready || !Playback.CheckDue(now)) return false;
        var c = Require();
        return c->DrawObject != null && c->EmoteController.OwnerObject == (BattleChara*)c &&
            !c->EmoteController.IsEmoting() && !c->EmoteController.IsInEmoteLoop();
    }

    internal bool ResetAnimation()
    {
        Playback.Reset();
        var c = Require();
        if (!Ready || c->DrawObject == null || c->EmoteController.OwnerObject != (BattleChara*)c) return false;
        var options = PlaybackOptions();
        if (options.VirtualTable == null) return false;
        c->SetMode(CharacterModes.Normal, 0);
        c->Timeline.BaseOverride = 0;
        c->EmoteController.SetPose(EmoteController.PoseType.Idle, 0, &options);
        return true;
    }

    private static int PoseCount(Character* c)
    {
        var kind = c->EmoteController.GetPoseKind();
        if (kind < 0 || kind > byte.MaxValue || !Enum.IsDefined((EmoteController.PoseType)kind)) return 0;
        var last = EmoteController.GetAvailablePoses((EmoteController.PoseType)kind);
        return last == byte.MaxValue ? 0 : last + 1;
    }

    internal void Move(NpcTransform transform, Vector3 origin)
    {
        if (!transform.Near(origin)) throw new InvalidOperationException(Strings.NpcDistanceError);
        var c = Require();
        var p = transform.Position;
        c->SetPosition(p.X, p.Y, p.Z);
        c->SetRotation(transform.Rotation);
        pitch = transform.Pitch;
        roll = transform.Roll;
        if (transform.Scale != scale) SetScale(c, transform.Scale);
    }

    private void SetScale(Character* c, float value)
    {
        c->Scale = scale = value;
        if (c->DrawObject != null) c->DrawObject->Scale = new Vector3(value);
    }

    internal static EmoteController.PlayEmoteOption PlaybackOptions() => new()
    {
        VirtualTable = EmoteController.PlayEmoteOption.StaticVirtualTablePointer,
        TargetId = 0,
        DisableLogMessage = true,
    };

    internal bool Play(ushort emote, int? pose)
    {
        var c = Require();
        if (!Ready || c->DrawObject == null || c->EmoteController.OwnerObject != (BattleChara*)c) return false;
        // PlayEmote reads the options even for untargeted emotes. Keep this value alive
        // for the whole native call, including when a pose dispatches an emote.
        var options = PlaybackOptions();
        if (options.VirtualTable == null) return false;
        if (pose is not { } number)
            return emote != 0 && !c->EmoteController.IsEmoting() && c->EmoteController.PlayEmote(emote, &options);
        if (emote != 0 || number < 1 || number > PoseCount(c)) return false;
        c->EmoteController.SetPose(c->EmoteController.GetPoseKind(), (byte)(number - 1), &options);
        return true;
    }

    internal void Remove()
    {
        try
        {
            var owned = Find();
            var validIndex = owned != null && index is > 0 && objects.GetObjectAddress(index.Value) == (nint)owned;
            ipc.Release(collection, profile, applied && validIndex ? index : null);
        }
        finally
        {
            collection = profile = null;
            if (slot is { } s && Find() != null)
                ClientObjectManager.Instance()->DeleteObjectByIndex(s, 0);
            slot = null;
        }
    }
}
