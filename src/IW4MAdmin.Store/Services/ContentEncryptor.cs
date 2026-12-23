using System.Security.Cryptography;
using System.Text;

namespace IW4MAdmin.Store.Services;

/// <summary>
/// Produces the payload IW4MAdmin's RemoteAssemblyHandler decrypts: base64(ciphertext + tag + nonce), AES-256-GCM,
/// key = PBKDF2-SHA512(password: subscription id, salt: instance id, 10,000 rounds). Every parameter is compiled
/// into deployed instances and must not change.
/// </summary>
public sealed class ContentEncryptor : IDisposable
{
    private const int KeyLength = 32;
    private const int TagLength = 16;
    private const int NonceLength = 12;
    private const int Iterations = 10_000;

    private readonly AesGcm _aes;

    /// <remarks>Both values must be exactly what the instance has in its config, including case and whitespace.</remarks>
    public ContentEncryptor(string subscriptionId, string instanceId)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(subscriptionId),
            Encoding.UTF8.GetBytes(instanceId), Iterations, HashAlgorithmName.SHA512, KeyLength);
        _aes = new AesGcm(key, TagLength);
    }

    /// <summary>Reads a file and encrypts it in place, so a large plugin is only held in memory once.</summary>
    public async Task<byte[]> EncryptAsync(FileStream file, CancellationToken token, ReadOnlyMemory<byte> prefix = default)
    {
        var length = checked(prefix.Length + (int)file.Length);
        var payload = new byte[length + TagLength + NonceLength];
        prefix.CopyTo(payload);
        await file.ReadExactlyAsync(payload.AsMemory(prefix.Length, length - prefix.Length), token);

        var content = payload.AsSpan(0, length);
        var tag = payload.AsSpan(length, TagLength);
        var nonce = payload.AsSpan(length + TagLength);
        RandomNumberGenerator.Fill(nonce);
        _aes.Encrypt(nonce, content, content, tag);
        return payload;
    }

    public void Dispose() => _aes.Dispose();
}
