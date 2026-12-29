using Microsoft.Extensions.AI;

namespace Zeeq.AgentCmd;

/// <summary>Which response rejections may use the existing profile retry allowance.</summary>
public enum OutputRetryMode
{
    /// <summary>Preserves transport-only retries and fallback.</summary>
    None,

    /// <summary>Retry malformed JSON, rejected text records and structural or schema violations.</summary>
    Parsing,

    /// <summary>Also retry returned business-rule rejections. Use only when regeneration can correct them.</summary>
    ParsingAndValidation,
}

/// <summary>How a destination requests JSON. Local result checks apply in every mode.</summary>
public enum JsonRequestMode
{
    /// <summary>Send the generated schema through the client's response format.</summary>
    NativeSchema,

    /// <summary>Ask for JSON and supply the schema as a prompt instruction.</summary>
    Json,

    /// <summary>Use ordinary text completion with a schema instruction.</summary>
    Prompt,
}

/// <summary>Resolves the wire format afresh for each profile without changing the frozen base prompt.</summary>
internal static class OutputPolicy
{
    internal static IEnumerable<ChatMessage> Prepare(
        ChatMessage[] messages,
        ChatOptions options,
        JsonRequestMode mode
    )
    {
        // ChatMessage.Clone shares its content list. Give each send its own list
        // so neither our schema instruction nor host additions accumulate on retry.
        var copy = messages
            .Select(m =>
            {
                var clone = m.Clone();
                clone.Contents = [.. m.Contents];
                return clone;
            })
            .ToArray();
        if (
            mode == JsonRequestMode.NativeSchema
            || options.ResponseFormat is not ChatResponseFormatJson { Schema: { } schema }
        )
        {
            // Explicit text parsers always own their grammar, even on a JSON profile.
            return copy;
        }

        options.ResponseFormat =
            mode == JsonRequestMode.Json ? ChatResponseFormat.Json : ChatResponseFormat.Text;
        copy[^1]
            .Contents.Add(
                new TextContent("\nReturn only JSON matching this schema:\n" + schema.GetRawText())
            );
        return copy;
    }
}
