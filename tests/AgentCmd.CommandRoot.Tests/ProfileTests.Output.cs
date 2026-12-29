using CommandRoot;
using Microsoft.Extensions.AI;
using Zeeq.AgentCmd;

namespace AgentCmd.CommandRoot.Tests;

/// <summary>Exercises output policy through generated commands and the actual profile loop.</summary>
public partial class ProfileTests
{
    static readonly ProfileKey Primary = Profiles.Instance.OpenAI;

    sealed class Journal(bool loseCompletion = false) : IExecutionJournal
    {
        public List<ExecutionEvent> Events { get; } = [];

        public ValueTask AppendAsync(ExecutionEvent record, CancellationToken cancellationToken)
        {
            Events.Add(record);
            if (loseCompletion && record.Kind == "attempt.finished")
            {
                throw new InvalidOperationException();
            }
            return ValueTask.CompletedTask;
        }
    }

    static Task<ChatResponse> Reply(string text, ChatFinishReason? finish = null) =>
        Task.FromResult(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
            {
                ResponseId = "wire-id",
                Usage = new() { InputTokenCount = 11, OutputTokenCount = 4 },
                FinishReason = finish,
            }
        );

    static Client Backup() => new((_, _) => Task.FromResult(Answer("backup")));

    [Test]
    [Arguments("not-json")]
    [Arguments("null")]
    [Arguments("""{"Total":1}""")]
    [Arguments("""{"Total":"oops","Currency":"USD"}""")]
    public async Task GeneratedJsonRetriesByDefaultAndKeepsOnlyTheWinningDocument(string invalid)
    {
        const string valid = """{"Total":12,"Currency":"USD","future":null}""";
        var cacheHints = new List<bool>();
        using var f = new Fixture(
            new(
                (_, _) =>
                {
                    // A host cache can use the signal without serializing anything onto the wire.
                    var bypass = AttemptScope.Current!.BypassCache;
                    cacheHints.Add(bypass);
                    return Reply(bypass ? valid : invalid);
                }
            ),
            Backup()
        );
        var result = (Outcome<Invoice>.Success)
            await f.Invocation.WithProfile(Primary).ExecuteAsync();
        var route = result.Snapshot.Routing!;
        await Assert.That(route.Attempts.Count).IsEqualTo(2);
        await Assert.That(cacheHints.SequenceEqual([false, true])).IsTrue();
        await Assert
            .That(
                route.Attempts[0]
                    is {
                        Outcome: "rejected",
                        Failure: FailureKind.InvalidOutput,
                        Rejection: OutputIssue.Parsing,
                        ResponseId: "wire-id",
                        InputTokens: 11,
                        OutputTokens: 4
                    }
            )
            .IsTrue();
        await Assert
            .That(route.Attempts[1] is { Kind: "retry", Outcome: "success", Rejection: null })
            .IsTrue();
        await Assert
            .That(((OutputDelivery.Stored)result.Delivery).Output.Value.GetRawText())
            .IsEqualTo(valid);
        await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(OutputRetryMode.Parsing, "BAD", 1)]
    [Arguments(OutputRetryMode.ParsingAndValidation, "BAD", 3)]
    [Arguments(OutputRetryMode.ParsingAndValidation, "THROW", 1)]
    public async Task OnlyExplicitBusinessRejectionsCanBeRetried(
        OutputRetryMode mode,
        string currency,
        int calls
    )
    {
        using var f = new Fixture(
            new((_, _) => Reply($$"""{"Total":2,"Currency":"{{currency}}"}""")),
            Backup(),
            policy: new(2, TimeSpan.Zero) { Output = mode }
        );
        var result = (Outcome<Invoice>.Failed)
            await new InterfaceValidationCommand(f.Runtime)
                .WithParameters(new("doc"))
                .WithProfile(Primary)
                .InRun(f.Run)
                .ExecuteAsync();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(calls);
        await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
        await Assert.That(result.Failure.Snapshot!.Routing!.ServedProfile).IsNull();
        await Assert
            .That(
                currency == "THROW"
                    ? result.Failure is ExecutionFailure.HookFailure { Phase: "ValidateResult" }
                    : result.Failure
                        is ExecutionFailure.InvalidOutput { Reason: "Currency is blocked" }
            )
            .IsTrue();
    }

    [Test]
    [Arguments(4)]
    [Arguments(3)]
    public async Task MixedFailuresKeepOneBudgetAndOneJournal(int limit)
    {
        var journal = new Journal();
        var formats = new List<ChatResponseFormat?>();
        int calls = 0;
        using var f = new Fixture(
            new(
                (options, _) =>
                {
                    formats.Add(options?.ResponseFormat);
                    return ++calls switch
                    {
                        1 => Unavailable(),
                        2 => Reply("a\n\nb"),
                        _ => Reply("a\na"),
                    };
                }
            ),
            new(
                (options, _) =>
                {
                    formats.Add(options?.ResponseFormat);
                    return Reply("a\nb");
                }
            ),
            budget: new(limit),
            policy: new(2, TimeSpan.Zero)
            {
                Output = OutputRetryMode.ParsingAndValidation,
                FallbackOnInvalidOutput = true,
            },
            primaryMode: JsonRequestMode.Json
        );
        var result = await new LineRecords(f.Runtime)
            .WithParameters(new("doc"))
            .InRun(f.Run)
            .WithProfile(Primary)
            .WithJournal(journal)
            .ExecuteAsync();
        var route = f.Records.Single().Snapshot!.Routing!;
        await Assert.That(route.Attempts.Count).IsEqualTo(limit);
        await Assert.That(route.Attempts[0].Failure == FailureKind.Transient).IsTrue();
        await Assert.That(route.Attempts[1].Rejection == OutputIssue.Parsing).IsTrue();
        await Assert.That(route.Attempts[2].Rejection == OutputIssue.Validation).IsTrue();
        await Assert.That(formats.All(x => x == ChatResponseFormat.Text)).IsTrue();
        await Assert.That(journal.Events.Count).IsEqualTo(limit * 2);
        await Assert
            .That(journal.Events.Select(e => e.Context.ExecutionId).Distinct().Count())
            .IsEqualTo(1);
        await Assert
            .That(journal.Events.Select(e => e.AttemptId).Distinct().Count())
            .IsEqualTo(limit);
        foreach (var attempt in route.Attempts)
        {
            var events = journal.Events.Where(e => e.AttemptId == attempt.AttemptId).ToArray();
            await Assert.That(events[0].Kind).IsEqualTo("attempt.started");
            await Assert.That(events[1].Kind).IsEqualTo("attempt.finished");
            await Assert.That(events[1].Rejection == attempt.Rejection).IsTrue();
        }
        if (limit == 3)
        {
            await Assert
                .That(
                    result
                        is Outcome<ItemBatch>.Failed
                        {
                            Failure: ExecutionFailure.InvalidOutput { Reason: "Duplicate SKU" }
                        }
                )
                .IsTrue();
            await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
            return;
        }

        var accepted = (Outcome<ItemBatch>.Success)result;
        await Assert.That(route.ServedProfile).IsEqualTo(Profiles.Instance.Anthropic.Id);
        var artifact = ((OutputDelivery.Stored)accepted.Delivery).Output;
        await Assert.That(artifact.SchemaVersion).IsEqualTo("normalized-v1/1");
        await Assert.That(artifact.Value.GetRawText()).IsEqualTo("""{"Items":["a","b"]}""");
        await Assert.That(accepted.Value.Items.SequenceEqual(["a", "b"])).IsTrue();
    }

    [Test]
    [Arguments(0, false, 0)]
    [Arguments(0, true, 1)]
    [Arguments(2, false, 0)]
    [Arguments(2, true, 1)]
    public async Task OnlyExplicitOutputFallbackSwitchesFormat(
        int retries,
        bool allow,
        int expected
    )
    {
        ChatResponseFormat? primary = null;
        ChatResponseFormat? secondary = null;
        using var f = new Fixture(
            new(
                (o, _) =>
                {
                    primary = o!.ResponseFormat;
                    return Reply("bad");
                }
            ),
            new(
                (o, _) =>
                {
                    secondary = o!.ResponseFormat;
                    return Task.FromResult(Answer("backup"));
                }
            ),
            policy: new(retries, TimeSpan.Zero) { FallbackOnInvalidOutput = allow },
            primaryMode: JsonRequestMode.Prompt,
            fallbackMode: JsonRequestMode.Json
        );
        var result = await f.Invocation.WithProfile(Primary).ExecuteAsync();
        await Assert.That(primary == ChatResponseFormat.Text).IsTrue();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(1 + retries);
        await Assert.That(f.Anthropic.Calls).IsEqualTo(expected);
        await Assert.That(f.OpenAI.Inputs.Select(i => i.Prompt).Distinct().Count()).IsEqualTo(1);
        await Assert.That(f.OpenAI.Inputs.First().Prompt.Contains("properties")).IsTrue();
        if (allow)
        {
            await Assert.That(secondary == ChatResponseFormat.Json).IsTrue();
            await Assert
                .That(f.Anthropic.Inputs.Single().Prompt)
                .IsEqualTo(f.OpenAI.Inputs.First().Prompt);
            await Assert.That(result is Outcome<Invoice>.Success).IsTrue();
        }
        else
        {
            await Assert
                .That(result is Outcome<Invoice>.Failed { Failure: ExecutionFailure.InvalidOutput })
                .IsTrue();
        }
    }

    [Test]
    public async Task ParserDefectsAndFilteredResponsesStop()
    {
        using var f = new Fixture(
            new((_, _) => Reply("throws")),
            Backup(),
            policy: new(2, TimeSpan.Zero) { FallbackOnInvalidOutput = true }
        );
        var result = await new LineRecords(f.Runtime)
            .WithParameters(new("doc"))
            .WithProfile(Primary)
            .InRun(f.Run)
            .ExecuteAsync();
        await Assert
            .That(
                result
                    is Outcome<ItemBatch>.Failed
                    {
                        Failure: ExecutionFailure.HookFailure { Phase: "Parse" }
                    }
            )
            .IsTrue();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(1);
        await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
        using var filtered = new Fixture(
            new((_, _) => Reply("", ChatFinishReason.ContentFilter)),
            Backup()
        );
        var rejected = await filtered.Invocation.WithProfile(Primary).ExecuteAsync();
        await Assert
            .That(rejected is Outcome<Invoice>.Failed { Failure: ExecutionFailure.InvalidOutput })
            .IsTrue();
        await Assert.That(filtered.OpenAI.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task LostCompletionBlocksFurtherSpendButPreservesAcceptance()
    {
        using var f = new Fixture(new((_, _) => Reply("bad")), Backup());
        var failed = await f
            .Invocation.WithProfile(Primary)
            .WithJournal(new Journal(true))
            .ExecuteAsync();
        await Assert
            .That(
                failed is Outcome<Invoice>.Failed { Failure: ExecutionFailure.ConfigurationFailure }
            )
            .IsTrue();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(1);
        await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
        using var ok = new Fixture(Backup(), Backup());
        var accepted = await ok
            .Invocation.WithProfile(Primary)
            .WithJournal(new Journal(true))
            .ExecuteAsync();
        await Assert.That(accepted is Outcome<Invoice>.Success).IsTrue();
    }

    [Test]
    public async Task TransportOnlyPolicyAndSmallerLimitAreDistinctForReplay()
    {
        var policy = new RetryPolicy(2, TimeSpan.Zero);
        using var legacy = new Fixture(
            new((_, _) => Reply("bad")),
            Backup(),
            policy: policy with
            {
                Output = OutputRetryMode.None,
            }
        );
        using var limited = new Fixture(
            new((_, _) => Reply("bad")),
            Backup(),
            policy: policy with
            {
                MaxOutputRetries = 1,
            }
        );
        using var automatic = new Fixture(new((_, _) => Reply("bad")), Backup(), policy: policy);
        var profiles = new[] { legacy, limited, automatic };
        foreach (var f in profiles)
        {
            var result = await f.Invocation.WithProfile(Primary).ExecuteAsync();
            await Assert
                .That(result is Outcome<Invoice>.Failed { Failure: ExecutionFailure.InvalidOutput })
                .IsTrue();
            await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
        }
        await Assert
            .That(profiles.Select(f => f.Router.GetRouteFingerprint(Primary)).Distinct().Count())
            .IsEqualTo(3);
        await Assert.That(profiles.Select(f => f.OpenAI.Calls).SequenceEqual([1, 2, 3])).IsTrue();
    }

    // A small authored descriptor isolates JSON Schema checks that a DTO reader
    // cannot express, such as a numeric minimum.
    sealed class Probe(
        CommandRuntime runtime,
        PromptDescriptor<InvoiceParameters, Invoice> descriptor
    ) : PromptCommand<InvoiceParameters, Invoice>(runtime, descriptor);

    static PromptDescriptor<InvoiceParameters, Invoice> Contract(string schema) =>
        new(
            "probe.output",
            1,
            "extraction",
            "",
            "{Document}",
            "hash",
            "invoice",
            new(() => System.Text.Json.JsonElement.Parse(schema)),
            TrustedProbeJson.Default.Invoice,
            input => input.Document,
            _ => "",
            _ => [],
            _ => null,
            _ => null
        )
        {
            VerifySchema = true,
        };

    [Test]
    public async Task LocalSchemaChecksWireBeforeProjectionAndPreflightsUnsupportedKeywords()
    {
        int calls = 0;
        using var f = new Fixture(
            new((_, _) => Task.FromResult(Answer("model", ++calls == 1 ? -1 : 2))),
            Backup()
        );
        var descriptor = Contract("""{"type":"object","properties":{"Total":{"minimum":0}}}""");
        var result = (Outcome<Invoice>.Success)
            await new Probe(f.Runtime, descriptor)
                .WithParameters(new("doc"))
                .InRun(f.Run)
                .WithProfile(Primary)
                .ExecuteAsync();
        await Assert.That(result.Value.Total).IsEqualTo(2m);
        await Assert
            .That(result.Snapshot.Routing!.Attempts.First().Rejection == OutputIssue.Structure)
            .IsTrue();

        var invalid = await new Probe(f.Runtime, Contract("""{"unknownRule":true}"""))
            .WithParameters(new("doc"))
            .InRun(f.Run)
            .WithProfile(Primary)
            .ExecuteAsync();
        await Assert
            .That(
                invalid
                    is Outcome<Invoice>.Failed { Failure: ExecutionFailure.ConfigurationFailure }
            )
            .IsTrue();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(2);
    }

    [Test]
    public async Task CancellationDuringValidationStopsBeforeTheNextReservation()
    {
        using var cts = new CancellationTokenSource();
        using var f = new Fixture(
            Backup(),
            Backup(),
            policy: new(2, TimeSpan.Zero) { Output = OutputRetryMode.ParsingAndValidation }
        );
        var contract = Contract("{}") with
        {
            ValidateResult = _ =>
            {
                cts.Cancel();
                return "rejected";
            },
        };
        var result = await new Probe(f.Runtime, contract)
            .WithParameters(new("doc"))
            .WithProfile(Primary)
            .InRun(f.Run)
            .ExecuteAsync(cts.Token);
        await Assert
            .That(result is Outcome<Invoice>.Failed { Failure: ExecutionFailure.Cancelled })
            .IsTrue();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(1);
        await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
    }

    [Test]
    public async Task AToolTranscriptCannotCauseAutomaticResubmission()
    {
        using var f = new Fixture(
            new(
                (_, _) =>
                    Task.FromResult(
                        new ChatResponse(
                            new ChatMessage(
                                ChatRole.Assistant,
                                [new FunctionCallContent("call", "charge"), new TextContent("bad")]
                            )
                        )
                    )
            ),
            Backup()
        );
        var result = (Outcome<Invoice>.Failed)
            await f.Invocation.WithProfile(Primary).ExecuteAsync();
        await Assert
            .That(
                result.Failure.Snapshot!.Routing!.Attempts.Single().Rejection == OutputIssue.Blocked
            )
            .IsTrue();
        await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
    }

    [Test]
    public async Task GeneratedStructuralFailureDoesNotRequireBusinessRuleOptIn()
    {
        using var f = new Fixture(
            new((_, _) => Reply("""{"Values":{"x":null},"NullableValues":{}}""")),
            Backup()
        );
        var result = (Outcome<GraphResult>.Failed)
            await new ExtractGraph(f.Runtime)
                .WithParameters(new("doc"))
                .WithProfile(Primary)
                .InRun(f.Run)
                .ExecuteAsync();
        await Assert
            .That(
                result.Failure.Snapshot!.Routing!.Attempts.All(a =>
                    a.Rejection == OutputIssue.Structure
                )
            )
            .IsTrue();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(3);
    }

    [Test]
    public async Task RawClientWithCorrelationStillOwnsItsSchemaAndResponse()
    {
        var schema = ChatResponseFormat.ForJsonSchema(
            System.Text.Json.JsonElement.Parse("{}"),
            "raw"
        );
        ChatResponseFormat? observed = null;
        using var f = new Fixture(
            new(
                (options, _) =>
                {
                    observed = options?.ResponseFormat;
                    return Reply("raw answer");
                }
            ),
            Backup(),
            primaryMode: JsonRequestMode.Prompt
        );
        using var raw = f.Router.For(
            Primary,
            new CommandExecutionContext(
                Guid.NewGuid(),
                "raw",
                1,
                "hash",
                AgentCmdContext.Capture(OperationContext.ForRun(f.Run))
            )
        );
        var answer = await raw.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "original")],
            new ChatOptions { ResponseFormat = schema }
        );
        await Assert.That(observed == schema).IsTrue();
        await Assert.That(answer.Text).IsEqualTo("raw answer");
        await Assert.That(f.OpenAI.Inputs.Single().Prompt).IsEqualTo("original");
    }

    [Test]
    public async Task TruncatedTextNeverPublishesAPartialBatch()
    {
        int calls = 0;
        using var f = new Fixture(
            new(
                (_, _) =>
                    ++calls == 1 ? Reply("SKU1", ChatFinishReason.Length) : Reply("SKU1\nSKU2")
            ),
            Backup()
        );
        var result = (Outcome<ItemBatch>.Success)
            await new LineRecords(f.Runtime)
                .WithParameters(new("doc"))
                .WithProfile(Primary)
                .InRun(f.Run)
                .ExecuteAsync();
        await Assert.That(result.Value.Items.Length).IsEqualTo(2);
        await Assert.That(f.OpenAI.Calls).IsEqualTo(2);
    }

    sealed class UnreadableInvoice : System.Text.Json.Serialization.JsonConverter<Invoice>
    {
        public override Invoice Read(
            ref System.Text.Json.Utf8JsonReader reader,
            Type type,
            System.Text.Json.JsonSerializerOptions options
        ) => throw new System.Text.Json.JsonException();

        public override void Write(
            System.Text.Json.Utf8JsonWriter writer,
            Invoice value,
            System.Text.Json.JsonSerializerOptions options
        ) => writer.WriteStringValue(value.Currency);
    }

    [Test]
    public async Task UnreadableNormalizedDocumentIsATerminalConfigurationFailure()
    {
        var context = new TrustedProbeJson(
            new System.Text.Json.JsonSerializerOptions { Converters = { new UnreadableInvoice() } }
        );
        var descriptor = Contract("{}") with
        {
            ResultType = context.Invoice,
            ParseResult = _ => new ParseResult<Invoice>.Parsed(new Invoice(1, "USD")),
        };
        using var f = new Fixture(
            Backup(),
            Backup(),
            policy: new(2, TimeSpan.Zero) { FallbackOnInvalidOutput = true }
        );
        var result = await new Probe(f.Runtime, descriptor)
            .WithParameters(new("doc"))
            .InRun(f.Run)
            .WithProfile(Primary)
            .ExecuteAsync();
        await Assert
            .That(
                result is Outcome<Invoice>.Failed { Failure: ExecutionFailure.ConfigurationFailure }
            )
            .IsTrue();
        await Assert.That(f.OpenAI.Calls).IsEqualTo(1);
        await Assert.That(f.Anthropic.Calls).IsEqualTo(0);
    }
}
