using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Zeeq.AgentCmd;

/// <summary>Validated, case-sensitive identifier of a configured routing profile.</summary>
public sealed record ProfileKey
{
    /// <summary>Validated profile identifier.</summary>
    public string Id
    {
        get;
    }
    private ProfileKey(string id) => Id = id;
    /// <summary>Validates a profile identifier without throwing.</summary>
    /// <param name="id">One to 128 ASCII letters, digits, periods, underscores or hyphens.</param>
    /// <param name="key">Validated key on success; otherwise null.</param>
    /// <returns>True when the identifier satisfies the profile-key rules.</returns>
    public static bool TryCreate(string? id, out ProfileKey? key)
    {
        key = null;
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            return false;
        }

        key = new(id);
        return true;
    }
    // A generator can call this from a consumer assembly. Not a security boundary.
    /// <summary>Creates a declared profile key or throws for an invalid identifier; intended for generated code.</summary>
    /// <param name="id">Profile identifier to validate.</param>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static ProfileKey Declare(string id) => TryCreate(id, out var key) ? key! : throw new ArgumentException("Invalid declared profile ID", nameof(id));
    /// <inheritdoc/>
    public override string ToString() => Id;
}
/// <summary>Static entry point for a generated catalog of declared profiles.</summary>
/// <typeparam name="TSelf">Concrete catalog type.</typeparam>
public interface IProfileCatalog<TSelf> where TSelf : IProfileCatalog<TSelf>
{
    /// <summary>Shared catalog instance.</summary>
    static abstract TSelf Instance
    {
        get;
    }
}
/// <summary>Declares a profile identifier on a catalog property for code generation.</summary>
/// <param name="id">Declared identifier, validated when the generated key is created.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ModelProfileAttribute(string id) : Attribute
{
    /// <summary>Profile identifier supplied to the declaration.</summary>
    public string Id { get; } = id;
}
/// <summary>Classification used to decide whether routing retries or falls back.</summary>
public enum FailureKind
{
    /// <summary>Temporary provider or transport failure eligible for retry.</summary>
    Transient,
    /// <summary>Provider rate limit eligible for retry.</summary>
    RateLimited,
    /// <summary>Provider or attempt timeout eligible for retry.</summary>
    Timeout,
    /// <summary>Non-retryable failure.</summary>
    Permanent,
    /// <summary>Caller-requested cancellation, which stops routing.</summary>
    Cancelled,
    /// <summary>The client returned a response that failed command output checks.</summary>
    InvalidOutput
}
/// <summary>Retry settings applied per profile before its fallback.</summary>
/// <param name="MaxRetries">Shared retry allowance after the first attempt. Positive values include parsing retries by default.</param>
/// <param name="InitialDelay">Initial exponential backoff delay; null uses the router default.</param>
/// <param name="UseJitter">Whether to randomize the backoff delay.</param>
public sealed record RetryPolicy(int MaxRetries = 0, TimeSpan? InitialDelay = null, bool UseJitter = true)
{
    /// <summary>Parsing shares MaxRetries with transport failures. Select None for transport-only behavior.</summary>
    public OutputRetryMode Output { get; init; } = OutputRetryMode.Parsing;

    /// <summary>Optional smaller cap on same-profile retries caused by rejected responses.</summary>
    public int? MaxOutputRetries
    {
        get; init;
    }

    /// <summary>Allow an eligible rejection to switch profiles even with zero same-profile retries.</summary>
    public bool FallbackOnInvalidOutput
    {
        get; init;
    }

    internal int OutputLimit => Output == OutputRetryMode.None ? 0 : Math.Min(MaxRetries, MaxOutputRetries ?? MaxRetries);

    internal bool Allows(OutputIssue issue) => issue switch
    {
        OutputIssue.Parsing or OutputIssue.Structure => Output != OutputRetryMode.None,
        OutputIssue.Validation => Output == OutputRetryMode.ParsingAndValidation,
        _ => false
    };
}
/// <summary>Shared limits across all retries and fallbacks in one execution.</summary>
/// <param name="MaxAttempts">Maximum total provider attempts.</param>
/// <param name="Timeout">Overall deadline; null uses the router default.</param>
public sealed record ExecutionBudget(int MaxAttempts = 6, TimeSpan? Timeout = null);
/// <summary>Provider, model and resilience policy associated with one profile key.</summary>
/// <param name="Key">Validated profile identity.</param>
/// <param name="Provider">Registered provider name.</param>
/// <param name="Model">Requested model or deployment identifier.</param>
/// <param name="Temperature">Optional profile default; a request override takes precedence.</param>
/// <param name="Retry">Retry policy; null selects the default.</param>
/// <param name="Fallback">Next profile after eligible retries are exhausted, if any.</param>
/// <param name="AttemptTimeout">Per-attempt deadline; null uses the router default.</param>
/// <param name="Defaults">Immutable inference defaults, applied below explicit request options.</param>
public sealed record ExecutionProfile(ProfileKey Key, string Provider, string Model, float? Temperature = null,
    RetryPolicy? Retry = null, ProfileKey? Fallback = null, TimeSpan? AttemptTimeout = null, ProfileDefaults? Defaults = null);
/// <summary>Provider client factory and optional exception classifier.</summary>
/// <param name="Factory">Creates or resolves the configured client pipeline.</param>
/// <param name="Classify">Maps provider exceptions to routing failure kinds; null uses the default classifier.</param>
/// <param name="OwnsClient">Whether the router disposes the client; false for DI-owned keyed clients.</param>
/// <param name="FixedModel">Explicit model or deployment binding; null declares per-request model selection.</param>
public sealed record ProviderRegistration(Func<IChatClient> Factory, Func<Exception, FailureKind>? Classify = null,
    bool OwnsClient = true, string? FixedModel = null);
/// <summary>Observed outcome of one provider call, including retries and fallback calls.</summary>
/// <param name="Number">One-based attempt number within the route.</param>
/// <param name="Profile">Profile selected for this attempt.</param>
/// <param name="Provider">Registered provider used.</param>
/// <param name="RequestModel">Model requested from the provider.</param>
/// <param name="Temperature">Effective request temperature, if any.</param>
/// <param name="Kind">Initial, retry or fallback attempt label.</param>
/// <param name="Outcome">One of success, rejected, failed or cancelled. A rejected response can carry billable usage.</param>
/// <param name="Failure">Classified failure, or null on success.</param>
/// <param name="ResponseModel">Model reported by the provider, if available.</param>
/// <param name="ResponseId">Provider response identifier, if available.</param>
/// <param name="InputTokens">Reported input usage, or null when unavailable.</param>
/// <param name="OutputTokens">Reported output usage, or null when unavailable.</param>
/// <param name="DurationSeconds">Elapsed attempt duration in seconds.</param>
/// <param name="Context">Optional execution context associated with the attempt.</param>
/// <param name="AttemptId">Identifier used to correlate attempt events.</param>
/// <param name="RequestSettings">Portable settings sent to the configured client pipeline, when captured.</param>
public sealed record Attempt(int Number, string Profile, string Provider, string RequestModel, float? Temperature, string Kind, string Outcome,
    FailureKind? Failure, string? ResponseModel, string? ResponseId, long? InputTokens, long? OutputTokens, double DurationSeconds,
    CommandExecutionContext? Context = null, Guid AttemptId = default, ProfileDefaults? RequestSettings = null)
{
    /// <summary>Safe output rejection category. The observed response ID and usage still describe the client call.</summary>
    public OutputIssue? Rejection
    {
        get; init;
    }
}
/// <summary>Evidence of the requested profile, serving profile and attempts for one route.</summary>
/// <param name="RequestedProfile">Initially requested profile identifier.</param>
/// <param name="ServedProfile">Profile that succeeded, or null when no attempt succeeded.</param>
/// <param name="Attempts">Ordered, read-only attempt evidence.</param>
public sealed record RouteCapture(string RequestedProfile, string? ServedProfile, IReadOnlyList<Attempt> Attempts);
/// <summary>Validated router or configuration and factory errors.</summary>
public closed record RouterBuildResult
{
    /// <summary>Successfully constructed router that owns its provider clients.</summary>
    /// <param name="Router">Created router.</param>
    public sealed record Ready(ProfileRouter Router) : RouterBuildResult;
    /// <summary>Router could not be created.</summary>
    /// <param name="Errors">Validation or provider-factory errors.</param>
    public sealed record Invalid(IReadOnlyList<string> Errors) : RouterBuildResult;
}
/// <summary>Routing failure with a classified kind and stable error code in the exception message.</summary>
/// <param name="kind">Failure classification.</param>
/// <param name="code">Stable routing error code.</param>
/// <param name="inner">Underlying exception, when available.</param>
public sealed class RouteException(FailureKind kind, string code, Exception? inner = null) : Exception(code, inner)
{
    /// <summary>Failure classification for this route.</summary>
    public FailureKind Kind { get; } = kind;
}

/// <summary>Activity and metric instruments for routing observations.</summary>
public static class ProfileTelemetry
{
    /// <summary>Shared instrumentation name for routing traces and metrics.</summary>
    public const string SourceName = "Zeeq.AgentCmd.Routing";
    /// <summary>Source of provider-attempt activities.</summary>
    public static readonly ActivitySource Activity = new(SourceName);
    /// <summary>Meter for provider attempts, duration and fallback counts.</summary>
    public static readonly Meter Meter = new(SourceName);
    internal static readonly Counter<long> Fallbacks = Meter.CreateCounter<long>("agentcmd.profile.fallbacks", "{transition}");
    internal static readonly Counter<long> Attempts = Meter.CreateCounter<long>("agentcmd.provider.attempts", "{attempt}");
    internal static readonly Histogram<double> AttemptDuration = Meter.CreateHistogram<double>("agentcmd.provider.attempt.duration", "s");
}

/// <summary>Routes through owned or borrowed clients; each For call returns an independent, non-owning request view.</summary>
public sealed class ProfileRouter : IDisposable
{
    readonly IReadOnlyDictionary<string, ExecutionProfile> profiles;
    sealed record RegisteredClient(IChatClient Client, Func<Exception, FailureKind> Classify, bool Owned, string? FixedModel);
    readonly Dictionary<string, RegisteredClient> providers;
    readonly IReadOnlyDictionary<string, ProviderRegistration> registrations;
    readonly object gate = new();
    readonly ExecutionBudget budget;
    bool disposed;
    /// <summary>Snapshot of the configured profiles.</summary>
    public IReadOnlyCollection<ExecutionProfile> Profiles => profiles.Values.ToArray();

    // A profile name is not a route identity: deployments can point the same
    // name at another model or fallback. Composition fingerprints the requested
    // route before spending; the actual serving model remains attempt evidence.
    /// <summary>Computes a deterministic fingerprint of the requested route and effective retry budget.</summary>
    /// <param name="key">Configured profile key at the start of the fallback chain.</param>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public string GetRouteFingerprint(ProfileKey key) => Fingerprint(key, profiles);

    string Fingerprint(ProfileKey key, IReadOnlyDictionary<string, ExecutionProfile> routeProfiles)
    {
        var value = new StringBuilder();
        void Part(string? text)
        {
            text ??= "";
            value.Append(text.Length).Append(':').Append(text);
        }
        string Number<T>(T number) where T : IFormattable => number.ToString(null, CultureInfo.InvariantCulture);
        Part(Number(budget.MaxAttempts));
        Part(Number((budget.Timeout ?? TimeSpan.FromSeconds(30)).Ticks));
        var profile = routeProfiles[key.Id];
        while (true)
        {
            Part(profile.Key.Id);
            Part(profile.Provider);
            Part(profile.Model);
            Part(profile.Temperature?.ToString("R", CultureInfo.InvariantCulture));
            var retry = profile.Retry ?? new();
            Part(Number(retry.MaxRetries));
            Part(retry.InitialDelay?.Ticks.ToString(CultureInfo.InvariantCulture));
            Part(retry.UseJitter ? "true" : "false");
            // Preserve transport-only fingerprints. The new parsing default changes
            // what can spend another attempt even on an unchanged profile.
            var outputFallback = retry.Output != OutputRetryMode.None && retry.FallbackOnInvalidOutput && profile.Fallback is not null;
            if (retry.OutputLimit > 0 || outputFallback)
            {
                Part("output-retry-v1");
                Part(retry.Output.ToString());
                Part(Number(retry.OutputLimit));
                Part(outputFallback ? "true" : "false");
            }
            if (profile.Defaults is { JsonMode: not JsonRequestMode.NativeSchema } output)
            {
                Part("json-mode-v1");
                Part(output.JsonMode.ToString());
            }
            Part(profile.AttemptTimeout?.Ticks.ToString(CultureInfo.InvariantCulture));
            if (profile.Defaults is { IsEmpty: false } || registrations[profile.Provider].FixedModel is not null)
            {
                // Append only for the new configuration surface. Existing
                // routes must keep their exact fingerprints across this upgrade.
                Part("profile-defaults-v1");
                Part(registrations[profile.Provider].FixedModel);
                Part(profile.Defaults?.Temperature?.ToString("R", CultureInfo.InvariantCulture));
                Part(profile.Defaults?.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture));
                Part(profile.Defaults?.ReasoningEffort?.ToString());
                Part(profile.Defaults?.TopP?.ToString("R", CultureInfo.InvariantCulture));
                Part(profile.Defaults?.TopK?.ToString(CultureInfo.InvariantCulture));
                Part(profile.Defaults?.ReasoningOutput?.ToString());
            }
            if (profile.Fallback is null)
            {
                break;
            }

            profile = routeProfiles[profile.Fallback.Id];
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString())));
    }
    private ProfileRouter(Dictionary<string, ExecutionProfile> profiles,
        Dictionary<string, RegisteredClient> providers, IReadOnlyDictionary<string, ProviderRegistration> registrations, ExecutionBudget budget)
    {
        this.profiles = new ReadOnlyDictionary<string, ExecutionProfile>(profiles);
        this.providers = providers;
        this.registrations = registrations;
        this.budget = budget;
    }

    /// <summary>Validates profile definitions and resolves configured clients only after validation succeeds.</summary>
    /// <param name="definitions">Profiles and their fallback chains.</param>
    /// <param name="registrations">Named provider factories and classifiers.</param>
    /// <param name="budget">Shared attempt and deadline limits; null uses defaults.</param>
    /// <returns>A router, or validation or factory errors. Owned clients created before a factory failure are disposed.</returns>
    public static RouterBuildResult TryCreate(IEnumerable<ExecutionProfile> definitions,
        IReadOnlyDictionary<string, ProviderRegistration> registrations, ExecutionBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(registrations);
        budget ??= new();
        var configured = definitions.ToArray();
        var configuredRegistrations = registrations.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (configuredRegistrations.Values.Any(registration => registration is null || registration.Factory is null))
        {
            return new RouterBuildResult.Invalid(Array.AsReadOnly(new[] { "A provider registration is missing its factory" }));
        }
        var errors = ValidateConfiguration(configured, configuredRegistrations.ToDictionary(pair => pair.Key, pair => pair.Value.FixedModel, StringComparer.Ordinal), budget);
        if (errors.Count > 0)
        {
            return new RouterBuildResult.Invalid(errors);
        }

        var profiles = configured.ToDictionary(profile => profile.Key.Id, StringComparer.Ordinal);
        var clients = new Dictionary<string, RegisteredClient>(StringComparer.Ordinal);
        try
        {
            foreach (var name in profiles.Values.Select(p => p.Provider).Distinct(StringComparer.Ordinal))
            {
                var registration = configuredRegistrations[name];
                var client = registration.Factory();
                if (client is null)
                {
                    throw new InvalidOperationException("Null provider");
                }

                clients.Add(name, new(client, registration.Classify ?? ClassifyDefault, registration.OwnsClient, registration.FixedModel));
                if (registration.FixedModel is { } fixedModel
                    && client.GetService<ChatClientMetadata>()?.DefaultModelId is { } actualModel
                    && !string.Equals(fixedModel, actualModel, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Client model binding does not match its registration");
                }
            }
        }
        catch
        {
            DisposeOwned(clients.Values);
            return new RouterBuildResult.Invalid(Array.AsReadOnly(new[] { "A provider factory or model binding failed" }));
        }
        return new RouterBuildResult.Ready(new(profiles, clients, configuredRegistrations, budget));
    }

    // Setup validation must run without creating SDK clients or resolving DI.
    // Keep it shared with TryCreate so the fluent and low-level paths agree.
    internal static IReadOnlyList<string> ValidateConfiguration(IReadOnlyList<ExecutionProfile> definitions,
        IReadOnlyDictionary<string, string?> clientModels, ExecutionBudget budget)
    {
        var errors = new List<string>();
        var profiles = new Dictionary<string, ExecutionProfile>(StringComparer.Ordinal);
        if (budget.MaxAttempts is < 1 or > 100 || budget.Timeout is { } timeout && (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(1)))
        {
            errors.Add("Invalid execution budget");
        }

        foreach (var p in definitions)
        {
            if (p is null || p.Key is null || !profiles.TryAdd(p.Key.Id, p))
            {
                errors.Add("Missing or duplicate profile ID");
                continue;
            }
            if (string.IsNullOrWhiteSpace(p.Provider) || !clientModels.TryGetValue(p.Provider, out var fixedModel))
            {
                errors.Add($"Provider missing for '{p.Key.Id}'");
            }
            else if (fixedModel is not null && !string.Equals(fixedModel, p.Model, StringComparison.Ordinal))
            {
                errors.Add($"Client model binding differs for '{p.Key.Id}'");
            }

            if (string.IsNullOrWhiteSpace(p.Model) || p.Temperature is float t && !float.IsFinite(t))
            {
                errors.Add($"Invalid settings for '{p.Key.Id}'");
            }

            if (p.Defaults is { } defaults && (!defaults.IsValid
                || p.Temperature is { } temperature && defaults.Temperature is { } otherTemperature && temperature != otherTemperature))
            {
                errors.Add($"Invalid request defaults for '{p.Key.Id}'");
            }

            if (p.Retry is { } r && (r.MaxRetries is < 0 or > 20 || r.MaxOutputRetries is < 0 or > 20 || !Enum.IsDefined(r.Output) || r.InitialDelay is { } d && (d < TimeSpan.Zero || d > TimeSpan.FromMinutes(1))))
            {
                errors.Add($"Invalid retry policy for '{p.Key.Id}'");
            }

            if (p.AttemptTimeout is { } a && (a <= TimeSpan.Zero || a > TimeSpan.FromHours(1)))
            {
                errors.Add($"Invalid attempt timeout for '{p.Key.Id}'");
            }
        }
        foreach (var p in profiles.Values)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            ExecutionProfile? current = p;
            while (current is not null)
            {
                if (!seen.Add(current.Key.Id))
                {
                    errors.Add($"Fallback cycle at '{p.Key.Id}'");
                    break;
                }
                if (current.Fallback is null)
                {
                    break;
                }

                if (!profiles.TryGetValue(current.Fallback.Id, out current))
                {
                    errors.Add($"Missing fallback for '{p.Key.Id}'");
                    break;
                }
            }
        }
        return errors.AsReadOnly();
    }
    /// <summary>Validates and freezes a dynamic route against host registrations and policy.</summary>
    /// <param name="route">Primary route and optional configured fallback.</param>
    /// <param name="modelPolicy">Host authorization and compatibility check for every route in the fallback chain.</param>
    /// <returns>A frozen route or bounded validation errors; no provider call is made.</returns>
    public DynamicRouteResult TryResolveRoute(ExecutionProfile route, Func<ExecutionProfile, bool> modelPolicy)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(modelPolicy);
        var routes = profiles.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (route.Key is null || routes.ContainsKey(route.Key.Id))
        {
            return new DynamicRouteResult.Invalid(Array.AsReadOnly(new[] { "Dynamic route key conflicts with a configured profile" }));
        }
        routes.Add(route.Key.Id, route);
        var errors = ValidateConfiguration(routes.Values.ToArray(), registrations.ToDictionary(pair => pair.Key, pair => pair.Value.FixedModel, StringComparer.Ordinal), budget);
        if (errors.Count > 0)
        {
            return new DynamicRouteResult.Invalid(errors);
        }
        try
        {
            // The fallback may use another client or model. Authorize every reachable
            // route before sending, even when its definition was configured at startup.
            var candidate = route;
            while (true)
            {
                if (!modelPolicy(candidate))
                {
                    return new DynamicRouteResult.Invalid(Array.AsReadOnly(new[] { "Dynamic route rejected by host policy" }));
                }
                if (candidate.Fallback is null)
                {
                    break;
                }
                candidate = routes[candidate.Fallback.Id];
            }
            lock (gate)
            {
                if (disposed)
                {
                    return new DynamicRouteResult.Invalid(Array.AsReadOnly(new[] { "Router is disposed" }));
                }
                if (!providers.ContainsKey(route.Provider))
                {
                    var registration = registrations[route.Provider];
                    var client = registration.Factory() ?? throw new InvalidOperationException();
                    try
                    {
                        var registered = new RegisteredClient(client, registration.Classify ?? ClassifyDefault, registration.OwnsClient, registration.FixedModel);
                        if (registration.FixedModel is { } fixedModel && client.GetService<ChatClientMetadata>()?.DefaultModelId is { } actual && !string.Equals(fixedModel, actual, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException();
                        }
                        providers.Add(route.Provider, registered);
                    }
                    catch
                    {
                        // A client that fails metadata validation never enters the pool.
                        // Do not dispose an alias still owned or borrowed by another registration.
                        if (registration.OwnsClient && !providers.Values.Any(item => ReferenceEquals(item.Client, client)))
                        {
                            try
                            {
                                client.Dispose();
                            }
                            catch { }
                        }
                        throw new InvalidOperationException();
                    }
                }
                return new DynamicRouteResult.Ready(new ResolvedRoute(this, route, new ReadOnlyDictionary<string, ExecutionProfile>(routes), Fingerprint(route.Key, routes)));
            }
        }
        catch
        {
            return new DynamicRouteResult.Invalid(Array.AsReadOnly(new[] { "Dynamic route policy or client initialization failed" }));
        }
    }

    /// <summary>Creates an independent non-owning request view for one route execution.</summary>
    /// <param name="key">Initially requested profile.</param>
    /// <param name="context">Optional execution identity for attempt events.</param>
    /// <param name="events">Optional observational event sink.</param>
    /// <param name="defaultTemperature">Fallback temperature after request and profile settings.</param>
    /// <param name="journal">Optional authoritative execution journal.</param>
    /// <returns>A view that does not own the router's provider clients.</returns>
    public RoutedProfileClient For(ProfileKey key, CommandExecutionContext? context = null, IExecutionEventSink? events = null, float? defaultTemperature = null, IExecutionJournal? journal = null) => new(this, key, context, events, defaultTemperature, journal);
    /// <summary>Disposes each distinct provider client owned by this router.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            DisposeOwned(providers.Values);
        }
    }

    static void DisposeOwned(IEnumerable<RegisteredClient> registrations)
    {
        var clients = registrations.ToArray();
        // Borrowed aliases remain DI-owned even if an owned factory returned
        // that same instance. Each distinct owned client is disposed once.
        foreach (var client in clients.Where(item => item.Owned)
            .Select(item => item.Client).Distinct<IChatClient>(ReferenceEqualityComparer.Instance)
            .Where(client => !clients.Any(item => !item.Owned && ReferenceEquals(item.Client, client))))
        {
            try
            {
                client.Dispose();
            }
            catch { }
        }
    }
    static FailureKind ClassifyDefault(Exception error) => error switch
    {
        OperationCanceledException or TimeoutException => FailureKind.Timeout,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => FailureKind.RateLimited,
        HttpRequestException { StatusCode: null } => FailureKind.Transient,
        HttpRequestException { StatusCode: { } s } when (int)s >= 500 || s == HttpStatusCode.RequestTimeout => FailureKind.Transient,
        _ => FailureKind.Permanent
    };
    static bool Eligible(FailureKind kind) => kind is FailureKind.Transient or FailureKind.RateLimited or FailureKind.Timeout;
    static async Task<ChatResponse> AwaitProvider(Task<ChatResponse> task, CancellationToken ct)
    {
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (!task.IsCompleted)
            {
                _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    internal async Task<CheckedOutput<TResult>> ExecuteAsync<TResult>(RoutedProfileClient view, IEnumerable<ChatMessage> input,
        ChatOptions? patch, Func<ChatResponse, CheckedOutput<TResult>> inspect, bool commandFormat, CancellationToken callerToken)
    {
        var records = new List<Attempt>();
        string? served = null;
        var requested = view.Key.Id;
        var parent = System.Diagnostics.Activity.Current;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        deadline.CancelAfter(budget.Timeout ?? TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var kind = "initial";
        try
        {
            if (disposed)
            {
                throw new RouteException(FailureKind.Permanent, "router_disposed");
            }

            var routeProfiles = view.RouteProfiles ?? profiles;
            if (!routeProfiles.TryGetValue(requested, out var profile))
            {
                throw new RouteException(FailureKind.Permanent, "profile_not_configured");
            }
            // The experiment supports text completion. Do not silently replay tool actions.
            if (patch?.Tools is { Count: > 0 })
            {
                throw new RouteException(FailureKind.Permanent, "tools_require_inner_model_call_routing");
            }

            var messages = input.Select(m => m.Clone()).ToArray();
            var bypassCache = false;
            parent?.SetTag("agentcmd.profile.requested", requested);
            while (true)
            {
                RegisteredClient provider;
                lock (gate)
                {
                    provider = providers[profile.Provider];
                }
                var retry = profile.Retry ?? new();
                FailureKind failure = FailureKind.Permanent;
                var outputRetries = 0;
                Exception? last = null;
                for (int i = 0; i <= retry.MaxRetries; i++)
                {
                    if (callerToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(callerToken);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        throw new RouteException(FailureKind.Timeout, "execution_deadline");
                    }

                    if (records.Count >= budget.MaxAttempts)
                    {
                        throw new RouteException(FailureKind.Permanent, "attempt_budget_exhausted");
                    }

                    using var attemptToken = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptToken.CancelAfter(profile.AttemptTimeout ?? TimeSpan.FromSeconds(10));
                    var options = patch?.Clone() ?? new();
                    options.ModelId = profile.Model;
                    options.Temperature = patch?.Temperature ?? profile.Temperature ?? profile.Defaults?.Temperature ?? view.DefaultTemperature;
                    profile.Defaults?.Apply(options);
                    // Snapshot before the client pipeline runs: middleware or the provider may mutate its options.
                    // Correlation is independent of command semantics. A raw IChatClient
                    // caller can supply a context and still owns its response format.
                    var mode = commandFormat ? profile.Defaults?.JsonMode ?? JsonRequestMode.NativeSchema : JsonRequestMode.NativeSchema;
                    var request = OutputPolicy.Prepare(messages, options, mode);
                    var requestSettings = new ProfileDefaults(options.Temperature, options.MaxOutputTokens,
                        options.Reasoning?.Effort, options.TopP, options.TopK, options.Reasoning?.Output)
                    {
                        JsonMode = mode
                    };
                    var number = records.Count + 1;
                    var attemptId = Guid.NewGuid();
                    var started = Stopwatch.StartNew();
                    ChatResponse? observed = null;
                    CheckedOutput<TResult>? decision = null;
                    bool completionLost = false;
                    if (view.Context is { } execution)
                    {
                        // Reserve before every send, including retries and fallback.
                        // A telemetry failure may be ignored; a journal failure may not.
                        var reserved = new ExecutionEvent("attempt.started", execution, attemptId, number, profile.Provider);
                        await ExecutionJournal.AppendAsync(view.Journal, reserved, callerToken);
                        await ExecutionEvents.EmitSafelyAsync(view.Events, reserved);
                    }
                    using (var span = ProfileTelemetry.Activity.StartActivity("agentcmd.provider.attempt", ActivityKind.Internal))
                    {
                        view.Context?.Tag(span);
                        span?.SetTag("agentcmd.attempt.id", attemptId.ToString());
                        span?.SetTag("agentcmd.profile", profile.Key.Id);
                        span?.SetTag("gen_ai.provider.name", profile.Provider);
                        span?.SetTag("gen_ai.request.model", options.ModelId);
                        span?.SetTag("agentcmd.attempt.number", number);
                        span?.SetTag("agentcmd.attempt.kind", kind);
                        try
                        {
                            // Provider capture reads this once at call start; a late completion keeps it.
                            using (view.Context is { } owner ? AttemptScope.Begin(new(owner, attemptId, number, profile.Key.Id, span?.Context ?? default)
                            {
                                BypassCache = bypassCache
                            }) : null)
                            {
                                observed = await AwaitProvider(provider.Client.GetResponseAsync(request, options, attemptToken.Token), attemptToken.Token).ConfigureAwait(false);
                            }
                            callerToken.ThrowIfCancellationRequested();
                            if (attemptToken.IsCancellationRequested)
                            {
                                throw new TimeoutException("Attempt exceeded its deadline");
                            }

                            if (observed is null)
                            {
                                throw new InvalidOperationException("Provider returned no response");
                            }
                            last = null;
                        }
                        catch (Exception error)
                        {
                            last = error;
                            if (callerToken.IsCancellationRequested)
                            {
                                failure = FailureKind.Cancelled;
                            }
                            else if (attemptToken.IsCancellationRequested)
                            {
                                failure = FailureKind.Timeout;
                            }
                            else
                            {
                                try
                                {
                                    failure = provider.Classify(error);
                                    if (failure == FailureKind.Cancelled)
                                    {
                                        failure = FailureKind.Timeout;
                                    }
                                }
                                catch { failure = FailureKind.Permanent; }
                            }
                            span?.SetStatus(ActivityStatusCode.Error);
                            span?.SetTag("error.type", failure.ToString());
                        }
                        // Acceptance belongs to this attempt, outside the provider catch.
                        // Rejection must retain the receipt and bypass provider classifiers.
                        if (last is null && observed is not null)
                        {
                            decision = inspect(observed);
                            if (callerToken.IsCancellationRequested || ct.IsCancellationRequested)
                            {
                                decision = null;
                                failure = callerToken.IsCancellationRequested ? FailureKind.Cancelled : FailureKind.Timeout;
                            }
                            else if (decision.Issue is { } issue)
                            {
                                failure = FailureKind.InvalidOutput;
                                span?.SetTag("agentcmd.output.issue", issue.ToString());
                            }
                            if (decision is not { Issue: null })
                            {
                                span?.SetStatus(ActivityStatusCode.Error);
                                span?.SetTag("error.type", failure.ToString());
                            }
                        }
                        started.Stop();
                        var outcome = decision switch
                        {
                            { Issue: null } => "success",
                            not null => "rejected",
                            _ => failure == FailureKind.Cancelled ? "cancelled" : "failed"
                        };
                        var attemptTags = new TagList { { "agentcmd.profile", profile.Key.Id }, { "gen_ai.provider.name", profile.Provider }, { "agentcmd.attempt.kind", kind }, { "outcome", outcome } };
                        if (decision?.Issue is { } category)
                        {
                            attemptTags.Add("agentcmd.output.issue", category.ToString());
                        }
                        ProfileTelemetry.Attempts.Add(1, attemptTags);
                        ProfileTelemetry.AttemptDuration.Record(started.Elapsed.TotalSeconds, attemptTags);
                        span?.SetTag("gen_ai.response.model", observed?.ModelId);
                        span?.SetTag("gen_ai.response.id", observed?.ResponseId);
                        records.Add(new(number, profile.Key.Id, profile.Provider, profile.Model, requestSettings.Temperature, kind, outcome, decision is { Issue: null } ? null : failure,
                            observed?.ModelId, observed?.ResponseId, observed?.Usage?.InputTokenCount, observed?.Usage?.OutputTokenCount, started.Elapsed.TotalSeconds, view.Context, attemptId, requestSettings)
                        {
                            Rejection = decision?.Issue
                        });
                        if (view.Context is { } completed)
                        {
                            var finished = new ExecutionEvent("attempt.finished", completed, attemptId, number, profile.Provider, outcome, observed?.Usage?.InputTokenCount, observed?.Usage?.OutputTokenCount) { Rejection = decision?.Issue };
                            try
                            {
                                await ExecutionJournal.AppendAsync(view.Journal, finished, CancellationToken.None);
                            }
                            catch (ExecutionJournalUnavailableException) { completionLost = true; }
                            await ExecutionEvents.EmitSafelyAsync(view.Events, finished);
                        }
                    }
                    if (decision is { Issue: null })
                    {
                        // A lost receipt still leaves a composition pending. Do not discard
                        // an accepted result or call the provider again to repair the journal.
                        served = profile.Key.Id;
                        parent?.SetTag("agentcmd.profile.served", served);
                        return decision;
                    }
                    if (callerToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(callerToken);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        throw new RouteException(FailureKind.Timeout, "execution_deadline", last);
                    }

                    if (decision?.Issue is { } rejection)
                    {
                        // Both kinds of retry consume the same profile allowance. Falling
                        // back changes destination and therefore needs separate consent.
                        var canRetry = i < retry.MaxRetries && outputRetries < retry.OutputLimit;
                        if (!retry.Allows(rejection) || records.Count >= budget.MaxAttempts
                            || !canRetry && (!retry.FallbackOnInvalidOutput || profile.Fallback is null))
                        {
                            return decision;
                        }
                        if (completionLost)
                        {
                            throw new ExecutionJournalUnavailableException();
                        }
                        bypassCache = true;
                        if (!canRetry)
                        {
                            break;
                        }
                        outputRetries++;
                    }
                    else if (!Eligible(failure))
                    {
                        throw new RouteException(failure, "provider_failure", last);
                    }
                    else if (completionLost && records.Count < budget.MaxAttempts && (i < retry.MaxRetries || profile.Fallback is not null))
                    {
                        // A missing durable receipt cannot authorize another paid send.
                        throw new ExecutionJournalUnavailableException();
                    }

                    if (records.Count >= budget.MaxAttempts)
                    {
                        throw new RouteException(FailureKind.Permanent, "attempt_budget_exhausted", last);
                    }

                    if (i < retry.MaxRetries)
                    {
                        var delay = Math.Min(30_000, (retry.InitialDelay ?? TimeSpan.FromMilliseconds(100)).TotalMilliseconds * Math.Pow(2, i));
                        if (retry.UseJitter)
                        {
                            delay *= .5 + Random.Shared.NextDouble() * .5;
                        }

                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(delay), ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested) { throw new RouteException(FailureKind.Timeout, "execution_deadline"); }
                        kind = "retry";
                    }
                }
                if (profile.Fallback is null)
                {
                    throw new RouteException(failure, "fallback_exhausted", last);
                }

                if (records.Count >= budget.MaxAttempts)
                {
                    throw new RouteException(FailureKind.Permanent, "attempt_budget_exhausted");
                }

                if (callerToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(callerToken);
                }

                if (ct.IsCancellationRequested)
                {
                    throw new RouteException(FailureKind.Timeout, "execution_deadline");
                }

                var next = routeProfiles[profile.Fallback.Id];
                var tags = new TagList { { "agentcmd.profile.requested", requested }, { "agentcmd.profile.from", profile.Key.Id },
                    { "agentcmd.profile.to", next.Key.Id }, { "agentcmd.fallback.reason", failure.ToString() } };
                parent?.AddEvent(new ActivityEvent("agentcmd.profile.fallback", tags: new ActivityTagsCollection(tags)));
                ProfileTelemetry.Fallbacks.Add(1, tags);
                profile = next;
                kind = "fallback";
            }
        }
        finally { view.Capture = new(requested, served, records.AsReadOnly()); }
    }
}

/// <summary>Single-execution routing view over shared router-owned provider clients; streaming is not supported.</summary>
public sealed class RoutedProfileClient : IChatClient
{
    readonly ProfileRouter router; internal ProfileKey Key
    {
        get;
    }
    internal IReadOnlyDictionary<string, ExecutionProfile>? RouteProfiles
    {
        get; private set;
    }
    internal CommandExecutionContext? Context
    {
        get;
    }
    internal IExecutionEventSink? Events
    {
        get;
    }
    internal IExecutionJournal? Journal
    {
        get;
    }
    internal float? DefaultTemperature
    {
        get;
    }
    /// <summary>Attempt evidence from the completed route, including unsuccessful routes; null before completion.</summary>
    public RouteCapture? Capture
    {
        get; internal set;
    }
    internal RoutedProfileClient(ProfileRouter router, ProfileKey key, CommandExecutionContext? context, IExecutionEventSink? events, float? defaultTemperature, IExecutionJournal? journal)
    {
        this.router = router;
        Key = key;
        Context = context;
        Events = events;
        DefaultTemperature = defaultTemperature;
        Journal = journal;
    }
    internal RoutedProfileClient(ProfileRouter router, ProfileKey key, IReadOnlyDictionary<string, ExecutionProfile> routes, CommandExecutionContext? context, IExecutionEventSink? events, float? defaultTemperature, IExecutionJournal? journal)
        : this(router, key, context, events, defaultTemperature, journal)
    {
        RouteProfiles = routes;
    }
    // Create one view per execution; provider clients and policies are shared by the owning router.
    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        (await router.ExecuteAsync<ChatResponse>(this, messages, options, static response => new(response), commandFormat: false, cancellationToken).ConfigureAwait(false)).Value!;

    // Carry typed state on the call stack. Shared provider clients never receive a
    // command object or a parser via ChatOptions or ambient state.
    internal Task<CheckedOutput<TResult>> ExecuteCheckedAsync<TResult>(IEnumerable<ChatMessage> messages, ChatOptions options,
        Func<ChatResponse, CheckedOutput<TResult>> inspect, CancellationToken cancellationToken) =>
        router.ExecuteAsync(this, messages, options, inspect, commandFormat: true, cancellationToken);
    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Streaming routing is not implemented.</exception>
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException("Streaming commitment needs a separate routing implementation");
    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    /// <summary>Releases the view; router-owned provider clients remain owned by the router.</summary>
    public void Dispose()
    {
    } // View never disposes router-owned provider clients.
}

/// <summary>Result of validating a dynamic route before any provider send.</summary>
public closed record DynamicRouteResult
{
    /// <summary>A route with a frozen fallback graph.</summary>
    /// <param name="Route">Validated route.</param>
    public sealed record Ready(ResolvedRoute Route) : DynamicRouteResult;
    /// <summary>Validation or initialization failed.</summary>
    /// <param name="Errors">Bounded error descriptions.</param>
    public sealed record Invalid(IReadOnlyList<string> Errors) : DynamicRouteResult;
}

/// <summary>Immutable route bound to its owning router and frozen fallback graph.</summary>
public sealed class ResolvedRoute
{
    readonly ProfileRouter router;
    readonly IReadOnlyDictionary<string, ExecutionProfile> routes;
    /// <summary>The validated primary route.</summary>
    public ExecutionProfile Profile
    {
        get;
    }
    /// <summary>Fingerprint of the frozen graph and budget.</summary>
    public string Fingerprint
    {
        get;
    }
    internal ResolvedRoute(ProfileRouter router, ExecutionProfile profile, IReadOnlyDictionary<string, ExecutionProfile> routes, string fingerprint)
    {
        this.router = router;
        this.routes = routes;
        Profile = profile;
        Fingerprint = fingerprint;
    }
    /// <summary>Creates an independent non-owning execution view.</summary>
    /// <param name="context">Optional execution identity.</param>
    /// <param name="events">Optional observational sink.</param>
    /// <param name="defaultTemperature">Temperature used only when no route or invocation value exists.</param>
    /// <param name="journal">Optional authoritative execution journal.</param>
    /// <returns>A request view over the router-owned clients.</returns>
    public RoutedProfileClient For(CommandExecutionContext? context = null, IExecutionEventSink? events = null, float? defaultTemperature = null, IExecutionJournal? journal = null) => new(router, Profile.Key, routes, context, events, defaultTemperature, journal);
}
