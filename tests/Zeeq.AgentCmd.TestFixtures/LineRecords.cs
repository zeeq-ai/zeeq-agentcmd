using Zeeq.AgentCmd;

namespace CommandRoot;

public sealed record ItemBatch(string[] Items);

/// <summary>The whole text response is one candidate even if a later line fails.</summary>
[PromptCommand("records.parse", VerifySchema = true)]
public sealed partial class LineRecords
    : PromptCommand<InvoiceParameters, ItemBatch>,
        IResultParser<ItemBatch>,
        IResultValidator<ItemBatch>
{
    const string Profile = "extraction";
    const string UserTemplate = "Return one SKU per line from {Document}";

    static ParseResult<ItemBatch> IResultParser<ItemBatch>.Parse(string text)
    {
        if (text == "throws")
        {
            throw new InvalidOperationException("private");
        }

        var lines = text.Split('\n');
        return lines.Any(string.IsNullOrWhiteSpace)
            ? new ParseResult<ItemBatch>.Invalid("Missing SKU")
            : new ParseResult<ItemBatch>.Parsed(new(lines));
    }

    public static string? ValidateResult(ItemBatch result) =>
        result.Items.Distinct().Count() == result.Items.Length ? null : "Duplicate SKU";
}
