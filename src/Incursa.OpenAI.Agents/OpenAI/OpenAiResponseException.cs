using System.Text.Json.Nodes;

namespace Incursa.OpenAI.Agents;

/// <summary>A failed, cancelled, incomplete or unterminated Responses request.</summary>
public sealed class OpenAiResponseException : InvalidOperationException
{
    internal OpenAiResponseException(string status, JsonObject? response, bool preserveRaw)
        : base($"Responses request ended with {status}.")
    {
        Status = status;
        ResponseId = response?["id"]?.GetValue<string>();
        Usage = AgentUsage.FromResponse(response?["usage"] as JsonObject, preserveRaw);
    }

    /// <summary>Terminal status or stream error.</summary>
    public string Status { get; }

    /// <summary>Identifier of the unsuccessful response, if available.</summary>
    public string? ResponseId { get; }

    /// <summary>Usage reported before the failure, including earlier turns in a run.</summary>
    public AgentUsage Usage { get; internal set; }
}
