using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using K4os.Compression.LZ4;

namespace Sidekick.Npcs;

// MCDF v1 uses legacy LZ4 blocks, not LZ4 frames. Bound both lengths before allocating.
internal sealed class McdfReader(BinaryReader input)
{
    private byte[] packed = [];
    private byte[] unpacked = [];
    private ReadOnlyMemory<byte> remaining;

    private void Read(Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            if (remaining.IsEmpty)
            {
                var flags = input.Read7BitEncodedInt();
                var size = input.Read7BitEncodedInt();
                var length = (flags & 1) != 0 ? input.Read7BitEncodedInt() : size;
                if (flags is < 0 or > 3 || size is <= 0 or > 16 * 1024 * 1024 || length <= 0 || length > size)
                    throw new InvalidDataException();
                if (packed.Length < length) packed = new byte[length];
                input.BaseStream.ReadExactly(packed.AsSpan(0, length));
                if ((flags & 1) == 0)
                    remaining = packed.AsMemory(0, length);
                else
                {
                    if (unpacked.Length < size) unpacked = new byte[size];
                    if (LZ4Codec.Decode(packed.AsSpan(0, length), unpacked.AsSpan(0, size)) != size)
                        throw new InvalidDataException();
                    remaining = unpacked.AsMemory(0, size);
                }
            }
            var count = Math.Min(remaining.Length, destination.Length);
            remaining.Span[..count].CopyTo(destination);
            remaining = remaining[count..];
            destination = destination[count..];
        }
    }

    private sealed record Entry(string[] GamePaths, int Length, string Hash);
    private sealed record Swap(string[] GamePaths, string FileSwapPath);
    private sealed record Header(string? GlamourerData, string? CustomizePlusData, string? ManipulationData,
        Entry[]? Files, Swap[]? FileSwaps);

    internal void Extract(NpcLook look, NpcFiles files)
    {
        Span<byte> prefix = stackalloc byte[9];
        Read(prefix);
        var size = BinaryPrimitives.ReadInt32LittleEndian(prefix[5..]);
        if (!prefix[..4].SequenceEqual("MCDF"u8) || prefix[4] != 1 || size is <= 0 or > NpcFiles.MaxJson)
            throw new InvalidDataException();
        var json = new byte[size];
        Read(json);
        var header = JsonSerializer.Deserialize<Header>(json) ?? throw new InvalidDataException();
        look.State = header.GlamourerData ?? "";
        look.Meta = header.ManipulationData ?? "";
        if (!string.IsNullOrEmpty(header.CustomizePlusData))
            look.Profile = Encoding.UTF8.GetString(Convert.FromBase64String(header.CustomizePlusData));
        foreach (var swap in header.FileSwaps ?? [])
            foreach (var path in swap.GamePaths)
                files.AddSwap(path, swap.FileSwapPath);
        foreach (var entry in header.Files ?? [])
            files.Add(entry.GamePaths, entry.Length, Read, entry.Hash);
        if (!look.NeedsCollection && look.State.Length == 0 && look.Profile.Length == 0)
            throw new InvalidDataException();
        if (!remaining.IsEmpty || input.BaseStream.Position != input.BaseStream.Length)
            throw new InvalidDataException();
    }
}
