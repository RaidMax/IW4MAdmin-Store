using System.Security.Cryptography;
using System.Text;

namespace IW4MAdmin.Store.Services;

/// <summary>
/// The random value an operator can put in IW4MAdmin's SubscriptionId setting. IW4MAdmin never interprets that
/// setting (it's a query parameter and a key derivation password), so it doesn't have to be an email. Only
/// letters, digits and dashes are used so the key survives Master's redirect, which doesn't escape the value.
/// </summary>
public static class StoreKey
{
    public const string Prefix = "IW4M-";

    /// <summary>API keys look different, so nobody puts the one that can publish plugins in their IW4MAdmin config.</summary>
    public const string ApiPrefix = "IW4MAPI-";

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"; // no I, L, O or U

    public static string Generate(string prefix = Prefix)
    {
        var random = RandomNumberGenerator.GetString(Alphabet, 32); // 160 bits
        return prefix + string.Join('-', random.Chunk(8).Select(c => new string(c)));
    }

    public static bool LooksLikeKey(string value) =>
        value.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static string Hash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim().ToUpperInvariant())));
}
