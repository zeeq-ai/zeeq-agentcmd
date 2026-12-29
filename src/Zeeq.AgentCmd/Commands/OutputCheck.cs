using System.Runtime.CompilerServices;
using System.Text.Json;
using Json.Schema;
using Microsoft.Extensions.AI;

namespace Zeeq.AgentCmd;

/// <summary>Classifies a rejected response without copying model text or validation messages into telemetry.</summary>
public enum OutputIssue
{
    /// <summary>The response failed to parse into a non-null result.</summary>
    Parsing,

    /// <summary>The local schema or generated structural checks rejected the response.</summary>
    Structure,

    /// <summary>The authored business validator returned a reason.</summary>
    Validation,

    /// <summary>An authored parser threw or returned an invalid decision.</summary>
    ParserFailure,

    /// <summary>The validation hook threw.</summary>
    ValidatorFailure,

    /// <summary>The command cannot produce or verify a replayable artifact.</summary>
    ContractFailure,

    /// <summary>A content filter or tool turn prevents automatic resubmission.</summary>
    Blocked,
}

/// <summary>
/// Carries the checked value and its exact storage projection through the router.
/// The caller attaches the final snapshot only after all attempts are recorded.
/// </summary>
internal sealed record CheckedOutput<TResult>(
    TResult? Value,
    JsonElement Document = default,
    OutputIssue? Issue = null,
    string? Reason = null
)
{
    internal static CheckedOutput<TResult> Reject(OutputIssue issue, string reason) =>
        new(default, Issue: issue, Reason: reason);

    internal ExecutionFailure Failure(
        CommandExecutionContext context,
        ExecutionSnapshot snapshot
    ) =>
        Issue switch
        {
            OutputIssue.ParserFailure => new ExecutionFailure.HookFailure(
                context,
                "Parse",
                snapshot
            ),
            OutputIssue.ValidatorFailure => new ExecutionFailure.HookFailure(
                context,
                "ValidateResult",
                snapshot
            ),
            OutputIssue.ContractFailure => new ExecutionFailure.ConfigurationFailure(
                context,
                Reason!,
                snapshot
            ),
            _ => new ExecutionFailure.InvalidOutput(context, Reason!, snapshot),
        };
}

/// <summary>
/// One output check per invocation. Parsing runs outside provider exception classification
/// so a bad answer cannot lose its provider receipt or masquerade as a network error.
/// </summary>
internal sealed class OutputCheck<TParameters, TResult>(
    PromptDescriptor<TParameters, TResult> descriptor
)
{
    // Generated descriptors share a lazy schema. A weak key avoids retaining a
    // host-created schema after its descriptor has gone out of scope.
    static readonly ConditionalWeakTable<Lazy<JsonElement>, JsonSchema> Schemas = new();
    readonly JsonSchema? verifier = descriptor.VerifySchema
        ? Schemas.GetValue(descriptor.Schema, static schema =>
            JsonSchema.Build(
                schema.Value,
                new BuildOptions
                {
                    Dialect = Dialect.Draft202012.With([], allowUnknownKeywords: false),
                }
            )
        )
        : null;

    internal ChatResponseFormat Format { get; } =
        descriptor.ParseResult is null
            ? ChatResponseFormat.ForJsonSchema(descriptor.Schema.Value, descriptor.SchemaName)
            : ChatResponseFormat.Text;

    internal CheckedOutput<TResult> Inspect(ChatResponse response)
    {
        // A filtered answer or an unfinished tool turn is not a malformed record.
        // A second send could replay a side effect or circumvent a refusal.
        if (
            response.FinishReason == ChatFinishReason.ContentFilter
            || response.FinishReason == ChatFinishReason.ToolCalls
            || response.Messages.LastOrDefault()?.Contents.Any(c => c is ErrorContent) == true
        )
        {
            return CheckedOutput<TResult>.Reject(
                OutputIssue.Blocked,
                "Filtered response or tool turn"
            );
        }

        // A token limit can cut a list exactly at a record boundary. A parser
        // cannot infer the missing tail from otherwise well-formed records.
        var result =
            response.FinishReason == ChatFinishReason.Length
                ? CheckedOutput<TResult>.Reject(OutputIssue.Parsing, "Truncated result")
                : Read(response);

        // A host-owned tool loop can include intermediate messages in a valid
        // completion. Accept its final answer but never replay an observed tool.
        if (
            result.Issue is OutputIssue.Parsing or OutputIssue.Structure or OutputIssue.Validation
            && response.Messages.Any(m =>
                m.Contents.Any(c => c is FunctionCallContent or FunctionResultContent)
            )
        )
        {
            return result with { Issue = OutputIssue.Blocked };
        }
        return result;
    }

    CheckedOutput<TResult> Read(ChatResponse response)
    {
        var type = descriptor.Contract?.Result ?? descriptor.ResultType!;
        JsonElement document;
        TResult? value;
        var parser = descriptor.ParseResult;
        try
        {
            if (parser is null)
            {
                // Project from the original document. Serializing the DTO would erase
                // unknown fields and explicit nulls needed by later grades.
                document = JsonElement.Parse(response.Text);
            }
            else
            {
                ParseResult<TResult> parsed;
                try
                {
                    parsed = parser(response.Text);
                }
                catch (Exception)
                {
                    return CheckedOutput<TResult>.Reject(
                        OutputIssue.ParserFailure,
                        "Parser failed"
                    );
                }
                if (parsed is ParseResult<TResult>.Invalid invalid)
                {
                    return CheckedOutput<TResult>.Reject(OutputIssue.Parsing, invalid.Reason);
                }
                if (parsed is not ParseResult<TResult>.Parsed { Value: not null } accepted)
                {
                    return CheckedOutput<TResult>.Reject(
                        OutputIssue.ParserFailure,
                        "Invalid parser decision"
                    );
                }

                // A custom grammar has no wire JSON. Validate and return the projection
                // that a pinned dependency will actually read back from the ledger.
                document = JsonSerializer.SerializeToElement(accepted.Value, type);
            }

            if (verifier is not null && !verifier.Evaluate(document).IsValid)
            {
                return CheckedOutput<TResult>.Reject(OutputIssue.Structure, "Schema violation");
            }

            value = document.Deserialize(type);
            if (value is null)
            {
                return CheckedOutput<TResult>.Reject(
                    parser is null ? OutputIssue.Parsing : OutputIssue.ContractFailure,
                    "Null result"
                );
            }
        }
        catch (JsonException) when (parser is null)
        {
            return CheckedOutput<TResult>.Reject(OutputIssue.Parsing, "Invalid JSON result");
        }
        catch (Exception)
        {
            // A broken converter or a failed normalization round trip cannot
            // be repaired by asking the model to produce another answer.
            return CheckedOutput<TResult>.Reject(
                OutputIssue.ContractFailure,
                "Result contract failed"
            );
        }

        try
        {
            var (reason, structural) = descriptor.CheckResult is { } check
                ? check(value)
                : (descriptor.ValidateResult(value), false);
            return reason is null
                ? new(value, document)
                : CheckedOutput<TResult>.Reject(
                    structural ? OutputIssue.Structure : OutputIssue.Validation,
                    reason
                );
        }
        catch (Exception)
        {
            return CheckedOutput<TResult>.Reject(OutputIssue.ValidatorFailure, "Validation failed");
        }
    }
}
