using System.Security.Cryptography;
using System.Text;

internal sealed class SiteCredentials
{
    private readonly Dictionary<string, byte[]> hashes = new();

    public SiteCredentials(IConfiguration config)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { "Law:AccessKey", "AI:Nvidia:ApiKey", "Law:BridgeKey" })
        {
            var key = config[name];
            if (name == "Law:BridgeKey" && string.IsNullOrEmpty(key)) continue;
            if (string.IsNullOrEmpty(key) || !Visible(key) || !unique.Add(key) ||
                (name == "Law:BridgeKey" && key.Length is < 32 or > 256))
                throw new InvalidOperationException($"Configure a valid, distinct {name}.");
        }

        foreach (var site in new[] { "law", "tech", "hygiene" })
        {
            var key = config[$"Sites:{site}"];
            if (key is not { Length: >= 32 and <= 256 } || !Visible(key) || !unique.Add(key))
                throw new InvalidOperationException($"Configure a valid, distinct Sites:{site}.");
            hashes.Add(site, Hash(key));
        }
    }

    public string? Identify(string? candidate)
    {
        if (candidate is not { Length: >= 32 and <= 256 }) return null;
        var hash = Hash(candidate);
        foreach (var (site, expected) in hashes)
            if (CryptographicOperations.FixedTimeEquals(expected, hash)) return site;
        return null;
    }

    private static bool Visible(string key) => key.All(c => c is >= '!' and <= '~');
    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
}
