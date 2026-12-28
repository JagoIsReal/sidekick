using System.Numerics;

namespace Sidekick.Npcs;

// Only the library is persisted. An actor and its transform always belong to one live session.
public enum NpcSource { Self, Chara, Mcdf, Design }

public sealed record NpcPreset(Guid Id, string Name, NpcSource Source, Guid DesignId = default)
{
    internal static bool HasAppearance(NpcSource? source, string path) => source switch
    {
        NpcSource.Self => true,
        NpcSource.Mcdf => Path.GetExtension(path).Equals(".mcdf", StringComparison.OrdinalIgnoreCase),
        NpcSource.Chara => Path.GetExtension(path).Equals(".chara", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    internal static string NextName(IEnumerable<NpcPreset> library, string format, Guid? editing = null)
    {
        var used = library.Where(n => n.Id != editing).Select(n => n.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var number = 1; ; number++)
        {
            // A through Z, then AA, AB, … without a counter in the configuration.
            var suffix = "";
            for (var n = number; n > 0; n /= 26)
            {
                n--;
                suffix = (char)('A' + n % 26) + suffix;
            }
            var candidate = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, suffix);
            if (!used.Contains(candidate)) return candidate;
        }
    }

    internal static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 48
        && !name.Any(char.IsControl) && !name.Contains("##", StringComparison.Ordinal);

    internal bool Valid => Id != Guid.Empty && ValidName(Name) && Enum.IsDefined(Source)
        && (Source == NpcSource.Design) == (DesignId != Guid.Empty);
}

internal readonly record struct NpcSession(ulong ContentId, uint Territory, uint World);
internal readonly record struct NpcTransform(Vector3 Position, float Rotation, float Scale = 1, float Pitch = 0, float Roll = 0)
{
    internal Quaternion Orientation => Quaternion.CreateFromYawPitchRoll(Rotation, Pitch, Roll);
    internal bool Tilted => Pitch != 0 || Roll != 0;
    internal Vector3 CenterOffset(float halfHeight) =>
        (Vector3.UnitY - Vector3.Transform(Vector3.UnitY, Orientation)) * halfHeight;

    internal bool Near(Vector3 origin) => float.IsFinite(Rotation) && Math.Abs(Pitch) <= MathF.Tau && Math.Abs(Roll) <= MathF.Tau
        && Scale is >= Relay.Protocol.MinScale and <= Relay.Protocol.MaxScale
        && Vector3.DistanceSquared(Position, origin) <= 100 * 100;
}

internal readonly record struct NpcView(Guid Id, NpcTransform Transform, Vector3? Label, int PoseCount, bool Ready,
    bool MissingProfile, ushort Emote = 0, int? Pose = null, bool Looping = false, string? RemoteName = null,
    bool ModelVisible = false, Relay.DownloadProgress? Download = null);

internal sealed class NpcLook
{
    internal const int EquipmentCount = 10;
    public byte[]? Customize { get; set; }
    public ulong[] Equipment { get; set; } = new ulong[EquipmentCount];
    public ulong[] Weapons { get; set; } = new ulong[2];
    public bool HatHidden { get; set; }
    public bool WeaponsHidden { get; set; }
    public bool Visor { get; set; }
    public string State { get; set; } = "";
    public string Profile { get; set; } = "";
    public string Meta { get; set; } = "";
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Swaps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool NeedsCollection => Files.Count != 0 || Swaps.Count != 0 || Meta.Length != 0;

    internal void Validate()
    {
        if (Equipment is not { Length: EquipmentCount } || Weapons is not { Length: 2 } ||
            Customize is { } c && (c.Length != FFXIVClientStructs.FFXIV.Client.Game.Character.CustomizeData.StructSize
            || c[0] is < 1 or > 8 || c[1] > 1 || c[2] is not (1 or 3 or 4) || c[3] > 100 ||
            (c[4] + 1) / 2 != c[0] || c[5] == 0))
            throw new InvalidDataException();
    }
}
