using System.Buffers.Text;

namespace Sidekick.Relay;

// Shared by the standalone server and the plugin. No character names, account IDs,
// local preset IDs, design IDs or local file paths are part of the wire format.
internal static class Protocol
{
    internal const int MaxPeers = 16;
    // Bound network payloads by size. A reply can combine scenes from all other peers.
    internal const int MaxSceneBytes = 128 * 1024;
    internal const int MaxReplyBytes = MaxPeers * MaxSceneBytes;
    internal const int MaxBundle = 512 * 1024 * 1024;
    internal const int LeaseMs = 8000;
    internal const float MinScale = 0.25f;
    internal const float MaxScale = 3f;
    internal const string ScenePath = "v1/scene";
    internal const string LoginPath = "v1/login";
    internal const string AccessHeader = "X-Sidekick-Access";
    internal const int MaxPasswordBytes = 512;
    internal const string SessionHeader = "X-Sidekick-Session";
    internal static string FilePath(Guid id) => $"v1/files/{id:N}";

    // Both the SHA-256 pin and the random invitation key survive the round trip in full.
    internal static string Invitation(string host, int port, string fingerprint, string key) =>
        $"{host}:{port}/{Base64Url.EncodeToString(Convert.FromHexString(fingerprint + key))}";

    internal static bool DecodeInvitation(string code, out string fingerprint, out string key)
    {
        fingerprint = key = "";
        Span<byte> data = stackalloc byte[64];
        if (code.Length != 86 || !Base64Url.IsValid(code) || !Base64Url.TryDecodeFromChars(code, data, out var length)
            || length != data.Length || Base64Url.EncodeToString(data) != code) return false;
        fingerprint = Convert.ToHexString(data[..32]);
        key = Convert.ToHexString(data[32..]);
        return true;
    }
}

internal sealed record Room(uint World, uint Territory, uint Instance, uint? District, int? Ward, int? Plot,
    int? RoomNumber, int? Division, bool Inside);

internal sealed record Appearance(byte[] Body, ulong[] Gear, ulong[] Weapons, bool HatHidden, bool WeaponsHidden, bool Visor)
{
    // EquipmentModelId carries a ushort ID, one variant and two dye bytes.
    internal const ulong EquipmentMask = 0xFF_FFFF_FFFF;

    internal bool Valid => Body is { Length: 26 } && Gear is { Length: 10 } && Weapons is { Length: 2 }
        && Gear.All(item => item <= EquipmentMask)
        && Body[0] is >= 1 and <= 8 && Body[1] <= 1 && Body[2] is 1 or 3 or 4 && Body[3] <= 100
        && (Body[4] + 1) / 2 == Body[0] && Body[5] != 0;
}

internal sealed record SceneNpc(Guid Id, string Name, float X, float Y, float Z, float Rotation,
    Appearance Look, ushort Emote, int? Pose, bool Loop, int Action, bool Bundle, int Redraw = 0,
    float Scale = 1, bool Pending = false, float Pitch = 0, float Roll = 0)
{
    internal bool Valid => Id != Guid.Empty && !string.IsNullOrWhiteSpace(Name) && Name.Length <= 48
        && !Name.Any(char.IsControl) && !Name.Contains("##", StringComparison.Ordinal)
        && Scale is >= Protocol.MinScale and <= Protocol.MaxScale
        && Math.Abs(Pitch) <= MathF.Tau && Math.Abs(Roll) <= MathF.Tau
        && Math.Abs(X) <= 10000 && Math.Abs(Y) <= 10000 && Math.Abs(Z) <= 10000 && Math.Abs(Rotation) <= MathF.Tau
        && Look is { Valid: true } && (Pose == null || Emote == 0 && Pose is > 0 and <= 255)
        && (!Loop || Emote > 0);
}

internal sealed record Scene(Room? Room, SceneNpc[] Actors)
{
    internal static readonly Scene Empty = new(null, []);
    internal bool Valid => Actors != null
        && (Room is { World: > 0, Territory: > 0 } || Room == null && Actors.Length == 0)
        && Actors.All(n => n is { Valid: true }) && Actors.DistinctBy(n => n.Id).Count() == Actors.Length;
}

internal sealed record Reply(Scene Scene, int Peers, Guid[] Missing);
