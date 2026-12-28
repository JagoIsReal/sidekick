using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Sidekick.Localization;
using Sidekick.Npcs;

namespace Sidekick.Relay;

internal enum RelayStatus { Connecting, Connected, Denied, PasswordRequired, Failed, Closed }
internal sealed class RelayRetry
{
    private long due;
    private int delay = 2000;

    internal bool Due(long now)
    {
        if (due == 0) due = now + delay;
        if (now < due) return false;
        due = 0;
        delay = Math.Min(30000, delay * 2);
        return true;
    }

    internal void Reset()
    {
        due = 0;
        delay = 2000;
    }
}
internal sealed record Outbound(Scene Scene, Dictionary<Guid, NpcLook> Packages, long Updated);
internal sealed record Incoming(Reply Reply, long Received);
internal sealed record DownloadProgress(Guid Id, long Received, long Total)
{
    internal float Fraction => (float)Received / Total;
    internal string Label => string.Format(Strings.Culture, Strings.NpcDownload, Megabytes(Received), Megabytes(Total));
    private static string Megabytes(long value) =>
        (value / 1_000_000d).ToString(value is > 0 and < 100_000 ? "0.0#####" : "0.0", Strings.Culture);
}

// Networking and disk I/O run off the game thread. The two sides exchange completed
// snapshots only. No game objects, native handles or player information are retained.
internal sealed class RelayClient
{
    private readonly CancellationTokenSource stop = new();
    private readonly string cache;
    private readonly ConcurrentDictionary<Guid, NpcLook> downloads = new();
    private readonly HashSet<Guid> failed = [];
    private readonly Dictionary<Guid, long> retired = [];
    private readonly Task worker;
    private Task? closing;
    private volatile Outbound outgoing = new(Scene.Empty, [], Environment.TickCount64);
    private volatile Incoming? incoming;
    private volatile RelayStatus status = RelayStatus.Connecting;
    private volatile Guid[] transferErrors = [];
    private volatile DownloadProgress? progress;
    private volatile bool transferring;

    internal RelayAddress Address { get; }
    internal RelayStatus Status => status;
    internal bool TransferFailed => transferErrors.Length != 0;
    internal bool Failed(Guid id) => transferErrors.Contains(id);
    internal DownloadProgress? Progress(Guid id) => progress is { } p && p.Id == id ? p : null;
    internal bool Transferring => transferring;
    internal Incoming? Latest => status == RelayStatus.Connected && incoming is { } result &&
        Environment.TickCount64 - result.Received < Protocol.LeaseMs ? result : null;
    internal NpcLook? Downloaded(Guid id) => downloads.GetValueOrDefault(id);

    internal RelayClient(RelayAddress address, string root)
    {
        Address = address;
        cache = Path.Combine(root, Guid.NewGuid().ToString("N"));
        worker = Task.Run(Run);
    }

    internal void Publish(Scene scene, Dictionary<Guid, NpcLook> packages) =>
        outgoing = new Outbound(scene, packages, Environment.TickCount64);

    private HttpClient Connect()
    {
        var secret = Address.Token();
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxConnectionsPerServer = 3,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert != null &&
                DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() && DateTime.UtcNow <= cert.NotAfter.ToUniversalTime()
                && string.Equals(Address.Fingerprint, cert.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase),
        };
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(Address.Address),
            MaxResponseContentBufferSize = Protocol.MaxReplyBytes,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        client.DefaultRequestHeaders.Add(Protocol.SessionHeader, Guid.NewGuid().ToString("N"));
        return client;
    }

    private async Task<bool> Login(HttpClient client, CancellationToken token)
    {
        var password = Address.Password();
        if (password == null) return false;
        try
        {
            using var body = new ByteArrayContent(password);
            using var response = await client.PostAsync(Protocol.LoginPath, body, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) return false;
            response.EnsureSuccessStatusCode();
            if (!response.Headers.TryGetValues(Protocol.AccessHeader, out var values)
                || values.SingleOrDefault() is not { Length: 64 } access || !access.All(char.IsAsciiHexDigit))
                throw new InvalidDataException();
            client.DefaultRequestHeaders.Add(Protocol.AccessHeader, access);
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private async Task Run()
    {
        try
        {
            using var client = Connect();
            var token = stop.Token;
            Task transfer = Task.CompletedTask;
            CancellationTokenSource? active = null;
            Guid sending = default, receiving = default;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var current = outgoing;
                    if (Environment.TickCount64 - current.Updated >= Protocol.LeaseMs) throw new TimeoutException();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(5000);
                    var scene = current.Scene;
                    if (TransferFailed && current.Packages.Count > 0)
                        scene = scene with { Actors = scene.Actors.Select(n => Failed(n.Id) ? n with { Bundle = false } : n).ToArray() };
                    using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(scene));
                    body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    using var response = await client.PostAsync(Protocol.ScenePath, body, timeout.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        status = RelayStatus.Denied;
                        return;
                    }
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        // A restarted relay invalidates all access tokens. Reconnect with a fresh client.
                        if (status == RelayStatus.Connected || client.DefaultRequestHeaders.Contains(Protocol.AccessHeader))
                            throw new HttpRequestException();
                        if (await Login(client, timeout.Token).ConfigureAwait(false)) continue;
                        status = RelayStatus.PasswordRequired;
                        return;
                    }
                    response.EnsureSuccessStatusCode();
                    var reply = await response.Content.ReadFromJsonAsync<Reply>(timeout.Token).ConfigureAwait(false);
                    if (reply?.Scene is not { Valid: true } || reply.Scene.Room != current.Scene.Room ||
                        reply.Peers is < 1 or > Protocol.MaxPeers || reply.Missing == null || reply.Missing.Length > scene.Actors.Length)
                        throw new InvalidDataException();
                    incoming = new Incoming(reply, Environment.TickCount64);
                    status = RelayStatus.Connected;
                    if (active != null && !transfer.IsCompleted &&
                        !(sending != Guid.Empty ? current.Packages.ContainsKey(sending)
                            : reply.Scene.Actors.Any(n => n.Id == receiving && n.Bundle)))
                        await active.CancelAsync().ConfigureAwait(false);
                    if (Address.Mods && transfer.IsCompleted)
                    {
                        await transfer.ConfigureAwait(false);
                        active?.Dispose();
                        active = null;
                        Prune(current, reply);
                        var upload = reply.Missing.FirstOrDefault(id => current.Packages.ContainsKey(id) && !failed.Contains(id));
                        var download = reply.Scene.Actors.FirstOrDefault(n => n.Bundle && !downloads.ContainsKey(n.Id) && !failed.Contains(n.Id));
                        if (upload != Guid.Empty || download != null)
                        {
                            active = CancellationTokenSource.CreateLinkedTokenSource(token);
                            sending = upload;
                            receiving = download?.Id ?? Guid.Empty;
                            var transferToken = active.Token;
                            transfer = Task.Run(() => Transfer(client, current, upload, download, transferToken));
                        }
                    }
                    await Task.Delay(300, token).ConfigureAwait(false);
                }
            }
            finally
            {
                if (status is not (RelayStatus.Denied or RelayStatus.PasswordRequired))
                    status = token.IsCancellationRequested ? RelayStatus.Closed : RelayStatus.Failed;
                incoming = null;
                await stop.CancelAsync().ConfigureAwait(false);
                try
                {
                    using var timeout = new CancellationTokenSource(1000);
                    using var response = await client.DeleteAsync(Protocol.ScenePath, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception) { /* The lease also expires on connection loss. */ }
                try { await transfer.ConfigureAwait(false); }
                finally { active?.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && status != RelayStatus.Connecting) { }
        catch (Exception ex) when (ex is CryptographicException or FormatException
            or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
        {
            status = RelayStatus.Denied;
        }
        catch (Exception) { status = RelayStatus.Failed; }
    }

    private void Prune(Outbound current, Reply reply)
    {
        var now = Environment.TickCount64;
        bool Visible(Guid id) => reply.Scene.Actors.Any(n => n.Id == id && n.Bundle);
        failed.RemoveWhere(id => !Visible(id) && !current.Packages.ContainsKey(id));
        if (failed.Count != transferErrors.Length) transferErrors = failed.ToArray();
        foreach (var id in downloads.Keys)
        {
            if (Visible(id)) { retired.Remove(id); continue; }
            if (retired.TryAdd(id, now) || now - retired[id] < Protocol.LeaseMs) continue;
            retired.Remove(id);
            downloads.TryRemove(id, out _);
            RemoveFolder(Path.Combine(cache, id.ToString("N")));
        }
    }

    private async Task Transfer(HttpClient client, Outbound current, Guid upload, SceneNpc? download, CancellationToken token)
    {
        var id = upload != Guid.Empty ? upload : download!.Id;
        var folder = Path.Combine(cache, id.ToString("N"));
        transferring = true;
        try
        {
            Directory.CreateDirectory(cache);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            using var temp = new FileStream(Path.Combine(cache, Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            if (upload != Guid.Empty)
            {
                RelayBundle.Write(temp, current.Packages[id], timeout.Token);
                temp.Position = 0;
                using var content = new StreamContent(temp);
                using var result = await client.PutAsync(Protocol.FilePath(id), content, timeout.Token).ConfigureAwait(false);
                result.EnsureSuccessStatusCode();
            }
            else
            {
                using var result = await client.GetAsync(Protocol.FilePath(id), HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                result.EnsureSuccessStatusCode();
                if (result.Content.Headers.ContentLength is not long length) throw new InvalidDataException();
                await using var input = await result.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await Download(input, temp, length, received => progress = new DownloadProgress(id, received, length), timeout.Token)
                    .ConfigureAwait(false);
                temp.Position = 0;
                Directory.CreateDirectory(folder);
                downloads[id] = RelayBundle.Read(temp, folder, download!.Look, timeout.Token);
            }
        }
        catch (Exception)
        {
            if (upload == Guid.Empty) RemoveFolder(folder);
            if (token.IsCancellationRequested) return;
            failed.Add(id);
            transferErrors = failed.ToArray();
        }
        finally { progress = null; transferring = false; }
    }

    internal static async Task Download(Stream input, Stream output, long length, Action<long> report, CancellationToken token)
    {
        if (length is <= 0 or > Protocol.MaxBundle) throw new InvalidDataException();
        var buffer = new byte[128 * 1024];
        long total = 0;
        long previous = 0;
        report(0);
        while (total < length)
        {
            var chunk = buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - total));
            var count = await input.ReadAsync(chunk, token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            await output.WriteAsync(chunk[..count], token).ConfigureAwait(false);
            total += count;
            if (total == length || total - previous >= buffer.Length) report(previous = total);
        }
    }

    // Called after the framework has removed the actors using these files.
    internal Task CloseAsync() => closing ??= CloseCore();

    private async Task CloseCore()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await worker.ConfigureAwait(false);
        downloads.Clear();
        outgoing = new Outbound(Scene.Empty, [], 0);
        await Task.Run(() => RemoveFolder(cache)).ConfigureAwait(false);
        stop.Dispose();
    }

    private static void RemoveFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
