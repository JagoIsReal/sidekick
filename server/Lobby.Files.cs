using Sidekick.Relay;

internal sealed partial class Lobby
{
    private readonly Dictionary<Guid, long> pending = [];

    internal async Task<IResult> Upload(Guid session, Guid id, HttpRequest request, CancellationToken token)
    {
        if (request.ContentLength is not > 0 or > Protocol.MaxBundle) return Results.BadRequest();
        var bytes = request.ContentLength.Value;
        lock (gate)
        {
            if (!Owns(session, id) || pending.ContainsKey(id) || bundles.ContainsKey(id)) return Results.Conflict();
            if (pending.Count >= 4 || pending.Values.Sum() + bundles.Values.Sum(f => f.Length) + bytes > 4L * 1024 * 1024 * 1024)
                return Results.StatusCode(503);
            pending.Add(id, bytes);
        }
        FileStream? file = null;
        try
        {
            file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await request.Body.CopyToAsync(file, token);
            await file.FlushAsync(token);
            lock (gate)
            {
                if (!Owns(session, id) || file.Length != bytes) return Results.Conflict();
                bundles.Add(id, file);
                file = null;
                return Results.NoContent();
            }
        }
        finally
        {
            file?.Dispose();
            lock (gate) pending.Remove(id);
        }
    }

    internal IResult Download(Guid session, Guid id)
    {
        lock (gate)
        {
            if (!guests.TryGetValue(session, out var guest) || guest.Scene.Room == null ||
                !guests.Any(p => p.Value.Scene.Room == guest.Scene.Room && Owns(p.Key, id)) ||
                !bundles.TryGetValue(id, out var file)) return Results.NotFound();
            var stream = new FileStream(file.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Results.Stream(stream, "application/octet-stream");
        }
    }
}
