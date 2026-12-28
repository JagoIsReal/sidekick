using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Sidekick.Npcs;

namespace Sidekick.Relay;

// Only game paths and lengths travel with the content. The recipient assigns every
// disk name and always uses the independently validated native appearance.
internal static class RelayBundle
{
    private sealed record Resource(string[] Paths, long Length);
    private sealed record Header(string State, string Profile, string Meta, Dictionary<string, string> Swaps,
        Resource[] Resources, bool Compressed = false);
    private const long MaxExpanded = 2L * 1024 * 1024 * 1024;

    internal static void Write(Stream output, NpcLook look, CancellationToken token)
    {
        var groups = look.Files.GroupBy(p => p.Value, StringComparer.OrdinalIgnoreCase).ToArray();
        var resources = groups.Select(g => new Resource(g.Select(p => p.Key).ToArray(), new FileInfo(g.Key).Length)).ToArray();
        var total = resources.Sum(r => r.Length);
        if (total > MaxExpanded) throw new InvalidDataException();
        var header = new Header(look.State, look.Profile, look.Meta, look.Swaps, resources);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(header);
        // Keep small bundles readable by previous clients.
        var compress = total + bytes.Length + 4 > 32 * 1024 * 1024;
        if (compress) bytes = JsonSerializer.SerializeToUtf8Bytes(header with { Compressed = true });
        if (bytes.Length > NpcFiles.MaxJson) throw new InvalidDataException();
        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        writer.Write(bytes.Length);
        writer.Write(bytes);
        using (var encoder = compress ? new DeflateStream(output, CompressionLevel.Fastest, true) : null)
            WriteFiles(encoder ?? output, groups.Select(g => g.Key).ToArray(), resources, token);
        if (output.Length > Protocol.MaxBundle) throw new InvalidDataException();
    }

    private static void WriteFiles(Stream output, string[] paths, Resource[] resources, CancellationToken token)
    {
        var buffer = new byte[128 * 1024];
        for (var i = 0; i < paths.Length; ++i)
        {
            using var input = File.OpenRead(paths[i]);
            if (input.Length != resources[i].Length) throw new InvalidDataException();
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
        }
    }

    internal static NpcLook Read(Stream input, string folder, Appearance appearance, CancellationToken token)
    {
        if (input.Length > Protocol.MaxBundle) throw new InvalidDataException();
        using var reader = new BinaryReader(input, Encoding.UTF8, true);
        var size = reader.ReadInt32();
        if (size is <= 0 or > NpcFiles.MaxJson) throw new InvalidDataException();
        var header = JsonSerializer.Deserialize<Header>(reader.ReadBytes(size)) ?? throw new InvalidDataException();
        if (header.Resources is not { Length: <= 4096 } ||
            header.Resources.Any(r => r is not { Length: > 0 and <= 256 * 1024 * 1024, Paths.Length: > 0 and <= 4096 })
            || header.Resources.Sum(r => r.Length) > MaxExpanded ||
            !header.Compressed && header.Resources.Sum(r => r.Length) != input.Length - input.Position ||
            header.Meta == null || header.Profile == null || header.State == null || header.Swaps == null)
            throw new InvalidDataException();

        var look = Native(appearance);
        look.Meta = header.Meta;
        look.Profile = header.Profile;
        look.State = header.State;
        var files = new NpcFiles(folder, look, token);
        foreach (var (source, target) in header.Swaps) files.AddSwap(source, target);
        using var decoder = header.Compressed ? new DeflateStream(input, CompressionMode.Decompress, true) : null;
        var content = decoder ?? input;
        foreach (var item in header.Resources) files.Add(item.Paths, item.Length, content.ReadExactly);
        if (content.ReadByte() != -1) throw new InvalidDataException();
        foreach (var key in look.Files.Keys) look.Files[key] = Path.Combine(folder, look.Files[key]);
        return look;
    }

    internal static NpcLook Native(Appearance a)
    {
        if (!a.Valid) throw new InvalidDataException();
        var look = new NpcLook
        {
            Customize = a.Body,
            Equipment = a.Gear,
            Weapons = a.Weapons,
            HatHidden = a.HatHidden,
            WeaponsHidden = a.WeaponsHidden,
            Visor = a.Visor,
        };
        look.Validate();
        return look;
    }
}
