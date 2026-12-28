using System.Security.Cryptography;
using System.Text;
using Sidekick.Npcs;

namespace Sidekick.Relay;

public sealed record RelayAddress(Guid Id, string Name, string Address, string Fingerprint, string Credential, bool Mods,
    string? PasswordCredential = null)
{
    internal bool Valid => Id != Guid.Empty && NpcPreset.ValidName(Name) && Endpoint(Address, out _)
        && Hex(Fingerprint) && !string.IsNullOrEmpty(Credential) && Credential.Length <= 2048;

    private static bool Hex(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static bool Endpoint(string address, out Uri? uri) => Uri.TryCreate(address, UriKind.Absolute, out uri)
        && uri.Scheme == "https" && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4
        && uri.Port > 0 && uri.AbsolutePath == "/" && uri.Query == "" && uri.UserInfo == "" && uri.Fragment == "";

    internal static RelayAddress? Parse(string name, string invitation, bool mods, RelayAddress? previous = null,
        string password = "", bool forgetPassword = false)
    {
        name = name.Trim();
        invitation = invitation.Trim();
        if (!NpcPreset.ValidName(name) || Encoding.UTF8.GetByteCount(password) > Protocol.MaxPasswordBytes
            || password.Length != 0 && string.IsNullOrWhiteSpace(password) || password.Any(char.IsControl)) return null;
        RelayAddress value;
        if (previous != null && invitation.Length == 0)
            value = previous with { Name = name, Mods = mods };
        else
        {
            if (!TryReadInvitation(invitation, out var endpoint, out var pin, out var key)) return null;
            value = new RelayAddress(previous?.Id ?? Guid.NewGuid(), name, endpoint, pin, Protect(key, pin), mods);
            if (previous?.Fingerprint == pin && previous.Address == endpoint)
                value = value with { PasswordCredential = previous.PasswordCredential };
        }
        if (password.Length != 0) return value with { PasswordCredential = Protect(password, value.Fingerprint) };
        return forgetPassword ? value with { PasswordCredential = null } : value;
    }

    internal static bool TryReadInvitation(string invitation, out string address, out string pin, out string key)
    {
        address = pin = key = "";
        if (invitation.Contains('#'))
        {
            // Invitations from earlier releases used https://host:port/#pin.secret.
            var parts = invitation.Split('#');
            if (parts.Length != 2 || !Endpoint(parts[0], out var url)) return false;
            var keys = parts[1].Split('.');
            if (keys.Length != 2 || !Hex(keys[0]) || !Hex(keys[1])) return false;
            address = url!.AbsoluteUri;
            pin = keys[0].ToUpperInvariant();
            key = keys[1];
            return true;
        }

        var slash = invitation.IndexOf('/');
        if (slash < 1) return false;
        var hostPort = invitation[..slash];
        var colon = hostPort.LastIndexOf(':');
        if (colon < 1 || Uri.CheckHostName(hostPort[..colon]) is not (UriHostNameType.Dns or UriHostNameType.IPv4)
            || !ushort.TryParse(hostPort.AsSpan(colon + 1), System.Globalization.NumberStyles.None, null, out var port)
            || port == 0 || !Endpoint($"https://{hostPort}/", out var uri)
            || !Protocol.DecodeInvitation(invitation[(slash + 1)..], out pin, out key)) return false;
        address = uri!.AbsoluteUri;
        return true;
    }

    private static string Protect(string value, string pin) => Convert.ToBase64String(ProtectedData.Protect(
        Encoding.UTF8.GetBytes(value), Convert.FromHexString(pin), DataProtectionScope.CurrentUser));

    private byte[] Unprotect(string value) => ProtectedData.Unprotect(Convert.FromBase64String(value),
        Convert.FromHexString(Fingerprint), DataProtectionScope.CurrentUser);

    internal string Token() => Encoding.ASCII.GetString(Unprotect(Credential));
    internal byte[]? Password() => PasswordCredential == null ? null : Unprotect(PasswordCredential);
}
