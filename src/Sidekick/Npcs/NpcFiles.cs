using System.Security.Cryptography;
using System.Text.Json;

namespace Sidekick.Npcs;

// One directory per preset. Never use a supplied file name, hash or game path as a disk path.
internal sealed class NpcFiles(string folder, NpcLook look, CancellationToken token)
{
    internal const int MaxJson = 16 * 1024 * 1024;
    private readonly byte[] buffer = new byte[128 * 1024];
    private long total;
    private int count;

    internal static bool GamePath(string path) => path is { Length: > 0 and <= 260 } && path[0] != '/'
        && !path.Contains("..") && !path.Contains("//")
        && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_')
        && Path.GetExtension(path).ToLowerInvariant() is ".mdl" or ".mtrl" or ".tex" or ".atex" or ".pap" or ".tmb"
            or ".avfx" or ".sklb" or ".skp" or ".phyb" or ".pbd" or ".eid" or ".scd" or ".shpk" or ".kdb";

    internal void AddSwap(string path, string target)
    {
        if (!GamePath(path) || !GamePath(target)) throw new InvalidDataException();
        look.Swaps[path] = target;
    }

    internal void Add(string[] paths, long length, Action<Span<byte>> read, string? hash = null)
    {
        if (length is <= 0 or > 256 * 1024 * 1024 || (total += length) > 2L * 1024 * 1024 * 1024 ||
            ++count > 4096 || paths.Length == 0 || !paths.All(GamePath) ||
            hash != null && (hash.Length is not (40 or 64) || !hash.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException();

        var file = count.ToString(System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(paths[0]);
        using var output = new FileStream(Path.Combine(folder, file), FileMode.CreateNew, FileAccess.Write);
        // Original MCDF v1 entries use SHA-1. Newer 64-character identifiers are opaque here.
        using var checksum = hash?.Length == 40 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
        while (length > 0)
        {
            token.ThrowIfCancellationRequested();
            var chunk = buffer.AsSpan(0, (int)Math.Min(length, buffer.Length));
            read(chunk);
            checksum?.AppendData(chunk);
            output.Write(chunk);
            length -= chunk.Length;
        }
        if (checksum != null && !Convert.ToHexString(checksum.GetHashAndReset()).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        foreach (var path in paths) look.Files[path] = file;
    }

    internal void Capture(Dictionary<string, HashSet<string>> resources)
    {
        foreach (var (target, aliases) in resources)
        {
            token.ThrowIfCancellationRequested();
            var paths = aliases.Where(GamePath).ToArray();
            if (paths.Length == 0) continue;
            if (Path.IsPathFullyQualified(target))
            {
                using var input = File.OpenRead(target);
                Add(paths, input.Length, input.ReadExactly);
            }
            else if (GamePath(target))
                foreach (var path in paths.Where(p => !p.Equals(target, StringComparison.OrdinalIgnoreCase)))
                    AddSwap(path, target);
        }
    }
}

internal sealed class NpcLibrary(string root)
{
    private string DirectoryFor(Guid id) => Path.Combine(root, id.ToString("N"));

    internal void Import(NpcPreset preset, NpcLook look, string path,
        Dictionary<string, HashSet<string>>? resources, CancellationToken token)
    {
        if (!preset.Valid) throw new InvalidDataException();
        var directory = DirectoryFor(preset.Id);
        if (Directory.Exists(directory)) throw new IOException();
        Directory.CreateDirectory(directory);
        try
        {
            var files = new NpcFiles(directory, look, token);
            if (preset.Source is NpcSource.Chara or NpcSource.Mcdf)
            {
                if (!NpcPreset.HasAppearance(preset.Source, path)) throw new InvalidDataException();
                using var input = File.OpenRead(path);
                if (preset.Source == NpcSource.Mcdf)
                {
                    using var reader = new BinaryReader(input);
                    new McdfReader(reader).Extract(look, files);
                }
                else
                {
                    if (input.Length > NpcFiles.MaxJson) throw new InvalidDataException();
                    using var doc = JsonDocument.Parse(input);
                    CharaReader.Apply(look, doc.RootElement);
                }
            }
            else if (resources != null)
                files.Capture(resources);

            token.ThrowIfCancellationRequested();
            look.Validate();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(look);
            if (bytes.Length > NpcFiles.MaxJson) throw new InvalidDataException();
            File.WriteAllBytes(Path.Combine(directory, "look.json"), bytes);
        }
        catch
        {
            Remove(preset.Id);
            throw;
        }
    }

    internal NpcLook Load(Guid id, CancellationToken token)
    {
        var directory = DirectoryFor(id);
        using var input = File.OpenRead(Path.Combine(directory, "look.json"));
        if (input.Length > NpcFiles.MaxJson) throw new InvalidDataException();
        var look = JsonSerializer.Deserialize<NpcLook>(input) ?? throw new InvalidDataException();
        look.Validate();
        foreach (var (key, file) in look.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!NpcFiles.GamePath(key) || !NpcFiles.GamePath(file) || file.Contains('/') ||
                !int.TryParse(Path.GetFileNameWithoutExtension(file), out _) || !File.Exists(Path.Combine(directory, file)))
                throw new InvalidDataException();
            look.Files[key] = Path.Combine(directory, file);
        }
        foreach (var (key, value) in look.Swaps)
            if (!NpcFiles.GamePath(key) || !NpcFiles.GamePath(value)) throw new InvalidDataException();
        if (look.Customize is null || look.Profile is null || look.State is null || look.Meta is null)
            throw new InvalidDataException();
        return look;
    }

    internal void Remove(Guid id)
    {
        var directory = DirectoryFor(id);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
