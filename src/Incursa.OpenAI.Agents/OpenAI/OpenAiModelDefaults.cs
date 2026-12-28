using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Incursa.OpenAI.Agents;

internal static class OpenAiModelDefaults
{
    internal static string DefaultModel =>
        Environment.GetEnvironmentVariable("OPENAI_DEFAULT_MODEL")?.ToLowerInvariant() ?? "gpt-6-luna";

    internal static JsonObject Resolve(string model, IReadOnlyDictionary<string, object?> settings)
    {
        JsonObject fields = JsonSerializer.SerializeToNode(settings, JsonSerializerOptions.Web)!.AsObject();
        fields.Remove("preserve_raw_usage");
        fields.Remove("timeout");
        foreach (string key in new[] { "extra_args", "extra_body" })
        {
            if (fields.Remove(key, out JsonNode? extra) && extra is JsonObject overrides)
            {
                foreach (var pair in overrides)
                {
                    fields[pair.Key] = pair.Value?.DeepClone();
                }
            }
        }

        if (fields.Remove("max_tokens", out JsonNode? maximum))
        {
            fields.TryAdd("max_output_tokens", maximum);
        }

        if (fields.Remove("response_include", out JsonNode? include))
        {
            fields.TryAdd("include", include);
        }

        const string logprobs = "message.output_text.logprobs";
        if (fields["top_logprobs"] is not null)
        {
            JsonArray includes = (fields["include"] ??= new JsonArray()).AsArray();
            if (!includes.Any(item => item?.ToString() == logprobs))
            {
                includes.Add(logprobs);
            }
        }

        bool reasoningModel = Regex.IsMatch(model, @"^gpt-0*(?:[5-9]|[1-9][0-9]+)(?:\.[0-9]+)?(?:-|\z)")
            && !Regex.IsMatch(model, @"^gpt-5(?:\.[123])?-chat-latest\z");
        if (fields.Remove("verbosity", out JsonNode? verbosity))
        {
            if (verbosity is not null)
            {
                (fields["text"] ??= new JsonObject())["verbosity"] = verbosity;
            }
        }
        else if (reasoningModel && !fields.ContainsKey("text"))
        {
            fields["text"] = new JsonObject { ["verbosity"] = "low" };
        }

        if (reasoningModel && !fields.ContainsKey("reasoning"))
        {
            bool sampling = fields["temperature"] is not null || fields["top_p"] is not null
                || (fields["include"] as JsonArray)?.Any(item => item?.ToString() == logprobs) == true;
            string? effort = Regex.Replace(model, @"-\d{4}-\d{2}-\d{2}\z", "") switch
            {
                "gpt-5" => "low",
                "gpt-5.2-pro" or "gpt-5.4-pro" => "medium",
                "gpt-5.1" or "gpt-5.2" or "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano" or "gpt-5.5"
                    or "gpt-5.6" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna" => "none",
                _ when model == "gpt-6-astra" => "low",
                _ when model == "gpt-6-luna" && sampling => "none",
                _ => null,
            };
            if (effort is not null)
            {
                fields["reasoning"] = new JsonObject { ["effort"] = effort };
            }
        }

        return fields;
    }

    internal static CancellationTokenSource? CreateTimeout(IReadOnlyDictionary<string, object?> settings, CancellationToken token)
    {
        if (!settings.TryGetValue("timeout", out object? timeout) || timeout is null)
        {
            return null;
        }

        TimeSpan duration = timeout is TimeSpan value ? value : TimeSpan.FromSeconds(Convert.ToDouble(timeout, System.Globalization.CultureInfo.InvariantCulture));
        if (duration <= TimeSpan.Zero || duration.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Model timeout must be a positive, finite duration.");
        }

        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(duration);
        return source;
    }
}
