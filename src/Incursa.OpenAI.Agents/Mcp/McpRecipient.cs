using System.Security.Cryptography;
using System.Text.Json;

namespace Incursa.OpenAI.Agents;

internal static class McpRecipient
{
    internal static string Id(Uri? url, string? connector, string name, object? schema = null)
    {
        // Bind decisions to a recipient without persisting credentials or configuration.
        byte[] identity = JsonSerializer.SerializeToUtf8Bytes(new { url, connector, name, schema });
        return Convert.ToHexString(SHA256.HashData(identity));
    }
}
