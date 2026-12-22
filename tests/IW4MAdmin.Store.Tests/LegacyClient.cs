using System.Net;
using System.Security.Cryptography;
using System.Text;
using Refit;

namespace IW4MAdmin.Store.Tests;

// Copied from IW4MAdmin (Application/API/Master/IMasterApi.cs and Application/Misc/RemoteAssemblyHandler.cs).
// Deployed instances can't be updated, so this must keep describing what they do. If a test using it fails, the
// store is wrong, not this file.

public class PluginSubscriptionContent
{
    public string Content { get; set; } = null!;
    public PluginType Type { get; set; }
}

public enum PluginType
{
    Binary,
    Script,
    CSharpScript,
    Bundle
}

[Headers("User-Agent: IW4MAdmin-RestEase")]
public interface IMasterApi
{
    [Get("/plugin_subscriptions")]
    Task<IEnumerable<PluginSubscriptionContent>> GetPluginSubscription([Query] string instance_id,
        [Query] string subscription_id);
}

public class LegacyClient(IMasterApi api, string id, string? subscriptionId)
{
    private const int KeyLength = 32;
    private const int TagLength = 16;
    private const int NonceLength = 12;
    private const int IterationCount = 10000;

    public async Task<List<(PluginType Type, byte[] Bytes)>> StartAsync() =>
        (await api.GetPluginSubscription(id, subscriptionId!)).Select(s => (s.Type, Decrypt(s.Content))).ToList();

    private byte[] Decrypt(string piece)
    {
        var byteContent = Convert.FromBase64String(piece);
        var encryptedContent = byteContent.Take(byteContent.Length - (TagLength + NonceLength)).ToArray();
        var tag = byteContent.Skip(byteContent.Length - (TagLength + NonceLength)).Take(TagLength).ToArray();
        var nonce = byteContent.Skip(byteContent.Length - NonceLength).Take(NonceLength).ToArray();
        var decryptedContent = new byte[encryptedContent.Length];

#pragma warning disable SYSLIB0060
        var keyGen = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(subscriptionId!), Encoding.UTF8.GetBytes(id), IterationCount, HashAlgorithmName.SHA512);
#pragma warning restore SYSLIB0060
        var encryption = new AesGcm(keyGen.GetBytes(KeyLength), TagLength);
        encryption.Decrypt(nonce, encryptedContent, tag, decryptedContent);
        return decryptedContent;
    }
}

/// <summary>
/// Stands in for Master, which answers with a redirect whose URL is built from the decoded query values:
/// "a%2Bb%40example.com" in, "a+b@example.com" out. A missing value becomes the text "None".
/// </summary>
public class MasterRedirect(HttpMessageHandler store) : DelegatingHandler(store)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
        string Arg(string name) => (query[name] ?? "None").Replace(" ", "%20");
        request.RequestUri = new Uri(
            $"https://localhost/plugin_subscriptions?subscription_id={Arg("subscription_id")}&instance_id={Arg("instance_id")}");
        return base.SendAsync(request, token);
    }
}
