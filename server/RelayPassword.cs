using System.Security.Cryptography;
using System.Text;
using Sidekick.Relay;

internal sealed class RelayPassword
{
    private const int Iterations = 600_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private readonly byte[] salt;
    private readonly byte[] hash;

    private RelayPassword(byte[] salt, byte[] hash) => (this.salt, this.hash) = (salt, hash);

    private static byte[] Derive(ReadOnlySpan<byte> password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);

    internal bool Verify(ReadOnlySpan<byte> password) => password.Length is > 0 and <= Protocol.MaxPasswordBytes
        && CryptographicOperations.FixedTimeEquals(hash, Derive(password, salt));

    private static bool Valid(string password) => !string.IsNullOrWhiteSpace(password) &&
        !password.Any(char.IsControl) && Encoding.UTF8.GetByteCount(password) <= Protocol.MaxPasswordBytes;

    internal static RelayPassword? Load(string path)
    {
        var saved = File.ReadAllText(path).Trim();
        if (saved == "off") return null;
        if (!saved.StartsWith("v1:", StringComparison.Ordinal)) throw new InvalidDataException();
        var data = Convert.FromBase64String(saved[3..]);
        if (data.Length != SaltBytes + HashBytes) throw new InvalidDataException();
        return new RelayPassword(data[..SaltBytes], data[SaltBytes..]);
    }

    internal static void Save(string path, string password)
    {
        var saved = "off";
        if (password.Length != 0)
        {
            if (!Valid(password)) throw new ArgumentException(nameof(password));
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var hash = Derive(Encoding.UTF8.GetBytes(password), salt);
            saved = "v1:" + Convert.ToBase64String([.. salt, .. hash]);
        }
        File.WriteAllText(path + ".tmp", saved);
        File.Move(path + ".tmp", path, true);
    }

    internal static bool Configure(string path)
    {
        while (true)
        {
            Console.Write("Mot de passe du relais (Entrée pour désactiver) > ");
            var password = ReadHidden();
            if (password == null) return false;
            if (password.Length > 0)
            {
                if (!Valid(password))
                {
                    Console.WriteLine("Choisissez un mot de passe non vide de 512 octets maximum.");
                    continue;
                }
                Console.Write("Confirmez le mot de passe > ");
                var confirmation = ReadHidden();
                if (confirmation == null) return false;
                if (password != confirmation)
                {
                    Console.WriteLine("Les deux mots de passe diffèrent. Réessayez.");
                    continue;
                }
            }
            Save(path, password);
            return true;
        }
    }

    private static string? ReadHidden()
    {
        if (Console.IsInputRedirected) return Console.ReadLine();
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key is ConsoleKey.Enter or ConsoleKey.Escape)
            {
                Console.WriteLine();
                return key.Key == ConsoleKey.Escape ? null : text.ToString();
            }
            if (key.Key == ConsoleKey.Backspace && text.Length != 0)
            {
                text.Length--;
                Console.Write("\b \b");
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
                Console.Write('*');
            }
        }
    }
}
