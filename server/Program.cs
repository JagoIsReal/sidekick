using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Sidekick.Relay;

const int port = 17443;
var local = args.Contains("--loopback");
var directory = Path.Combine(AppContext.BaseDirectory, local ? "private-local" : "private");
Directory.CreateDirectory(directory);
var passwordPath = Path.Combine(directory, "mot-de-passe.dat");
if (args.Contains("--password"))
{
    if (!RelayPassword.Configure(passwordPath)) return 1;
    Console.WriteLine("Réglage enregistré. Relancez le relais pour l’appliquer.");
    return 0;
}
var addressFile = Path.Combine(directory, "adresse.txt");
var address = local ? "127.0.0.1" : File.Exists(addressFile) ? File.ReadAllText(addressFile).Trim() : "";
while (Uri.CheckHostName(address) is not (UriHostNameType.IPv4 or UriHostNameType.Dns))
{
    Console.Write("IP publique ou domaine (sans https:// ni port) : ");
    address = Console.ReadLine()?.Trim() ?? throw new InvalidOperationException("Adresse requise.");
}
if (!local) File.WriteAllText(addressFile, address);

if (!File.Exists(passwordPath))
{
    if (local) RelayPassword.Save(passwordPath, "");
    else if (!RelayPassword.Configure(passwordPath)) return 1;
}
RelayPassword? password;
try { password = RelayPassword.Load(passwordPath); }
catch (Exception ex) when (ex is InvalidDataException or FormatException)
{
    Console.Error.WriteLine("Fichier de mot de passe invalide. Utilisez Mot-de-passe.cmd pour le remplacer.");
    return 1;
}
// Only issued after authenticating on the pinned TLS connection. Invalidated at restart.
var accessText = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var access = Encoding.ASCII.GetBytes(accessText);
using var logins = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
{
    PermitLimit = 32,
    Window = TimeSpan.FromMinutes(1),
    QueueLimit = 0,
});
var keyPath = Path.Combine(directory, "cle.txt");
if (!File.Exists(keyPath)) File.WriteAllText(keyPath, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
var secret = File.ReadAllText(keyPath).Trim();
if (secret.Length != 64 || !secret.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Clé invalide.");
var certificatePath = Path.Combine(directory, "identite.pfx");
if (!File.Exists(certificatePath))
{
    using var key = RSA.Create(3072);
    var request = new CertificateRequest("CN=Sidekick Relay", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
    using var identity = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
    File.WriteAllBytes(certificatePath, identity.Export(X509ContentType.Pfx));
}
// Windows Schannel needs a user key container for the server handshake.
using var cert = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, null, X509KeyStorageFlags.UserKeySet);
var fingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256);
var invitation = Protocol.Invitation(address, port, fingerprint, secret);
var bearer = Encoding.ASCII.GetBytes("Bearer " + secret);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxConcurrentConnections = 80;
    options.Limits.MaxRequestBodySize = Protocol.MaxBundle;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    options.Listen(local ? System.Net.IPAddress.Loopback : System.Net.IPAddress.Any, port, listener =>
    {
        listener.Protocols = HttpProtocols.Http1AndHttp2;
        listener.UseHttps(cert);
    });
});
await using var app = builder.Build();
using var lobby = new Lobby();
using var cleanup = new Timer(_ => lobby.Expire(Environment.TickCount64), null, 1000, 1000);
app.Use(async (context, next) =>
{
    var headers = context.Request.Headers;
    if (!CryptographicOperations.FixedTimeEquals(bearer, Encoding.ASCII.GetBytes(headers.Authorization.ToString()))
        || !Guid.TryParseExact(headers[Protocol.SessionHeader], "N", out var session) || session == Guid.Empty)
    {
        context.Response.StatusCode = 401;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    if (password != null && context.Request.Path != "/" + Protocol.LoginPath &&
        !CryptographicOperations.FixedTimeEquals(access, Encoding.ASCII.GetBytes(headers[Protocol.AccessHeader].ToString())))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Items["session"] = session;
    await next(context);
});
static Guid Session(HttpContext context) => (Guid)context.Items["session"]!;
app.MapPost("/" + Protocol.LoginPath, async (HttpContext context) =>
{
    if (password == null || context.Request.ContentLength is not > 0 or > Protocol.MaxPasswordBytes)
        return Results.BadRequest();
    using var lease = logins.AttemptAcquire();
    if (!lease.IsAcquired) return Results.StatusCode(429);
    var input = new byte[(int)context.Request.ContentLength.Value];
    try
    {
        await context.Request.Body.ReadExactlyAsync(input, context.RequestAborted);
        if (!password.Verify(input)) return Results.StatusCode(403);
        context.Response.Headers[Protocol.AccessHeader] = accessText;
        return Results.NoContent();
    }
    finally { CryptographicOperations.ZeroMemory(input); }
});
app.MapPost("/" + Protocol.ScenePath, async (HttpContext context) =>
{
    if (!context.Request.HasJsonContentType() || context.Request.ContentLength is not > 0 or > Protocol.MaxSceneBytes)
        return Results.BadRequest();
    try
    {
        var scene = await context.Request.ReadFromJsonAsync<Scene>(context.RequestAborted);
        if (scene is not { Valid: true }) return Results.BadRequest();
        var result = lobby.Sync(Session(context), scene, Environment.TickCount64);
        return result == null ? Results.Conflict() : Results.Json(result);
    }
    catch (JsonException) { return Results.BadRequest(); }
});
app.MapDelete("/" + Protocol.ScenePath, (HttpContext context) =>
{
    lobby.Leave(Session(context));
    return Results.NoContent();
});
app.MapPut("/v1/files/{id:guid}", (HttpContext context, Guid id) =>
    lobby.Upload(Session(context), id, context.Request, context.RequestAborted));
app.MapGet("/v1/files/{id:guid}", (HttpContext context, Guid id) => lobby.Download(Session(context), id));

try { await app.StartAsync(); }
catch (IOException)
{
    Console.Error.WriteLine($"Impossible de démarrer le relais. Vérifiez que le port TCP {port} est disponible.");
    if (!Console.IsInputRedirected)
    {
        Console.WriteLine("Appuyez sur Entrée pour quitter.");
        Console.ReadLine();
    }
    return 1;
}
File.WriteAllText(Path.Combine(directory, "invitation.txt"), invitation);
Console.WriteLine($"Sidekick Relay | https://{address}:{port} | Ctrl+C pour arrêter");
Console.WriteLine(password == null ? "Mot de passe désactivé" : "Mot de passe activé");
Console.WriteLine($"Invitation privée à copier dans Sidekick ({Path.GetFileName(directory)}/invitation.txt)");
Console.WriteLine(invitation);
await app.WaitForShutdownAsync();
return 0;
