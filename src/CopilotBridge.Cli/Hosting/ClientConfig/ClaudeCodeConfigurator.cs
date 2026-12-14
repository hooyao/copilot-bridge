using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;

namespace CopilotBridge.Cli.Hosting.ClientConfig;

/// <summary>
/// Configures Claude Code to point at the bridge by editing its settings JSON.
/// Supports both global (<c>~/.claude/settings.json</c>) and repo
/// (<c>./.claude/settings.local.json</c>, the personal gitignored file) scopes.
/// </summary>
/// <remarks>
/// The merge is surgical: only the bridge's own <c>env</c> keys are written; every
/// other key in the file (statusLine, enabledPlugins, effortLevel, …) is preserved
/// via a <see cref="JsonNode"/> DOM edit. <see cref="JsonNode"/> read/modify/write is
/// AOT-safe — it does not use reflection-based serialization.
/// </remarks>
internal sealed class ClaudeCodeConfigurator : IClientConfigurator
{
    /// <summary>The env key for the Anthropic API base URL Claude Code calls.</summary>
    private const string BaseUrlKey = "ANTHROPIC_BASE_URL";

    /// <summary>The (unused-by-bridge but required-by-Claude-Code) auth token env key.</summary>
    private const string AuthTokenKey = "ANTHROPIC_AUTH_TOKEN";

    /// <summary>Placeholder auth token — Claude Code requires the var to be set, but
    /// the bridge authenticates to Copilot with the stored GitHub token and ignores
    /// this value entirely.</summary>
    private const string AuthTokenPlaceholder = "copilot-bridge";

    /// <summary>User-owned switch for Claude Code's streaming→non-streaming
    /// recovery. The connection command observes it for status and never changes
    /// it.</summary>
    private const string FallbackKey = "CLAUDE_CODE_DISABLE_NONSTREAMING_FALLBACK";

    /// <summary>
    /// User-owned first-party assertion used by Claude Code's context-window
    /// policy. The connection command observes and preserves it.
    /// </summary>
    private const string Assume1mKey = "_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL";

    /// <summary>
    /// User-owned Claude Code error-reporting switch. The connection command does
    /// not choose a telemetry policy.
    /// </summary>
    private const string DisableErrorReportingKey = "DISABLE_ERROR_REPORTING";

    /// <summary>
    /// User-owned Claude Code parsed-SSE-event idle setting, observed for status
    /// but never derived from a bridge timeout.
    /// </summary>
    private const string StreamIdleTimeoutKey = ClaudeCodeTimeoutPolicy.StreamIdleKey;

    private const string ByteIdleTimeoutKey = ClaudeCodeTimeoutPolicy.ByteIdleKey;

    /// <summary>
    /// User-owned Claude Code request-attempt timeout, observed for status but
    /// never set by this connection command.
    /// </summary>
    private const string RequestTimeoutKey = ClaudeCodeTimeoutPolicy.RequestTimeoutKey;

    private const string StreamWatchdogKey = ClaudeCodeTimeoutPolicy.StreamWatchdogKey;
    private const string ByteWatchdogKey = ClaudeCodeTimeoutPolicy.ByteWatchdogKey;
    private const string RetryKey = ClaudeCodeTimeoutPolicy.RetryKey;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // Relaxed escaping so PRESERVED user values keep their bytes: the default
        // (HTML-safe) encoder rewrites &, <, >, +, and all non-ASCII as \uXXXX, which
        // would silently mangle an unrelated key like a statusLine command containing
        // `&&` or a CJK/emoji value — breaking the surgical-preserve guarantee.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ClientId => "claude-code";

    public IReadOnlyList<ConfigScope> SupportedScopes { get; } = [ConfigScope.Global, ConfigScope.Repo];

    public Task<ConfigPlan> PlanAsync(BridgeConnection connection, ConfigScope scope, CancellationToken ct) =>
        Task.FromResult(Plan(connection, scope));

    public ConfigPlan Plan(BridgeConnection connection, ConfigScope scope)
    {
        var path = ResolvePath(scope);
        var original = File.Exists(path) ? File.ReadAllText(path) : null;

        var (newContent, summary) = BuildContent(original, connection);

        return new ConfigPlan(ClientId, scope, path, newContent, original, summary);
    }

    /// <summary>
    /// The pure merge: given the current file content (or null when the file does not
    /// exist), produce the new content and a human-readable summary. No filesystem
    /// access — this is the seam contract tests exercise directly.
    /// </summary>
    /// <exception cref="ClientConfigException">The file is non-empty but is not
    /// parseable as a JSON object. Merging would silently discard the user's unrelated
    /// keys, so the merge refuses rather than overwrite — the caller aborts without
    /// touching the file.</exception>
    internal static (string Content, IReadOnlyList<string> Summary) BuildContent(
        string? original, BridgeConnection connection)
    {
        var root = ParseObjectOrThrow(original);
        var summary = MergeInto(root, connection);

        // Trailing newline: editors and git generally expect a final newline; keeps
        // re-runs byte-stable and diffs clean.
        var content = root.ToJsonString(WriteOptions) + "\n";
        return (content, summary);
    }

    public string? Apply(ConfigPlan plan) => ConfigFileWriter.Write(plan);

    public ConfigState Read(BridgeConnection connection, ConfigScope scope)
    {
        var path = ResolvePath(scope);
        var expected = connection.ClaudeCodeBaseUrl;

        if (!File.Exists(path))
        {
            return new ConfigState(ClientId, scope, path, Exists: false,
                ConfiguredForBridge: false, CurrentBaseUrl: null, ExpectedBaseUrl: expected,
                Details: ["not configured (file does not exist)"]);
        }

        // Read must stay tolerant — `config status` should never crash on a malformed
        // file. Report it plainly instead of throwing.
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }

        if (root is null)
        {
            return new ConfigState(ClientId, scope, path, Exists: true,
                ConfiguredForBridge: false, CurrentBaseUrl: null, ExpectedBaseUrl: expected,
                Details: ["file is not a JSON object (cannot read — fix or remove it, then re-run)"]);
        }

        var env = root["env"] as JsonObject;
        var current = AsStringOrNull(env?[BaseUrlKey]);
        var authPresent = env?[AuthTokenKey] is not null;
        // "Configured for bridge" means the base URL points at THIS bridge's Claude Code
        // routes (`/claude` and its `/cc` alias), not merely that ANTHROPIC_BASE_URL is set — a config
        // aimed at some other Anthropic-compatible endpoint must read as "not pointed at
        // bridge", not as a drifted bridge config. The port/host may legitimately differ
        // (a bridge on another port is still a bridge, just drifted), so we key off the
        // route suffix rather than the full expected URL.
        var pointsAtBridge = ProtocolPaths.IsClaudeBaseUrl(current);

        var details = new List<string>();
        details.Add(current is null
            ? $"{BaseUrlKey}: (unset)"
            : $"{BaseUrlKey}: {current}");
        details.Add($"{AuthTokenKey}: {(authPresent ? "present" : "(unset)")}");
        details.Add(DescribeObserved(env, FallbackKey));
        details.Add(DescribeObserved(env, Assume1mKey));
        details.Add(DescribeObserved(env, DisableErrorReportingKey));
        details.Add(DescribeObserved(env, StreamIdleTimeoutKey));
        details.Add(DescribeObserved(env, ByteIdleTimeoutKey));
        details.Add(DescribeObserved(env, RequestTimeoutKey));
        details.Add(DescribeObserved(env, StreamWatchdogKey));
        details.Add(DescribeObserved(env, ByteWatchdogKey));
        details.Add(DescribeObserved(env, RetryKey));

        var drift = pointsAtBridge && !authPresent
            ? new[] { $"required {AuthTokenKey} is missing" }
            : [];

        return new ConfigState(ClientId, scope, path, Exists: true,
            ConfiguredForBridge: pointsAtBridge, CurrentBaseUrl: pointsAtBridge ? current : null,
            ExpectedBaseUrl: expected,
            Details: details,
            AdditionalDriftFacts: drift);
    }

    /// <summary>
    /// Render one client-owned timeout key for <c>config status</c> without
    /// inventing a bridge-derived expected value.
    /// </summary>
    private static string DescribeObserved(JsonObject? env, string key)
    {
        if (env is null || !env.TryGetPropertyValue(key, out var node))
            return $"{key}: (unset)";

        var display = node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : node?.ToJsonString() ?? "null";
        return $"{key}: {display}";
    }

    /// <summary>
    /// Read a JSON node as a string, or <c>null</c> if it is absent or not a string.
    /// Tolerant by design: a hand-edited file where an env value is a number/bool (e.g.
    /// <c>"CLAUDE_CODE_DISABLE_NONSTREAMING_FALLBACK": 1</c> instead of the string
    /// <c>"1"</c>) must not crash <c>config status</c> —
    /// <see cref="JsonNode.GetValue{T}"/> would throw
    /// <see cref="System.InvalidOperationException"/> on a type mismatch.
    /// </summary>
    private static string? AsStringOrNull(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// Apply the bridge's managed keys to the <c>env</c> object, preserving all other
    /// content. Returns human-readable summary lines for <c>--dry-run</c>.
    /// </summary>
    private static IReadOnlyList<string> MergeInto(JsonObject root, BridgeConnection connection)
    {
        var summary = new List<string>();

        JsonObject env;
        if (!root.TryGetPropertyValue("env", out var envNode))
        {
            env = new JsonObject();
            root["env"] = env;
        }
        else if (envNode is JsonObject existingEnv)
        {
            env = existingEnv;
        }
        else
        {
            throw new ClientConfigException(
                "Existing settings env value is not a JSON object. Refusing to replace it "
                + "so unrelated client settings are not lost. Fix the env value, then re-run.");
        }

        // base_url — always force-written (this is the point of the command).
        env[BaseUrlKey] = connection.ClaudeCodeBaseUrl;
        summary.Add($"set env.{BaseUrlKey} = {connection.ClaudeCodeBaseUrl}");

        // auth token — fill only if absent; preserve any existing value.
        if (env[AuthTokenKey] is null)
        {
            env[AuthTokenKey] = AuthTokenPlaceholder;
            summary.Add($"set env.{AuthTokenKey} = {AuthTokenPlaceholder} (was unset)");
        }
        else
        {
            summary.Add($"kept env.{AuthTokenKey} (already set)");
        }

        summary.Add(
            "preserved client-owned timeout, retry, watchdog, 1M/first-party, telemetry, and fallback settings");

        return summary;
    }

    /// <summary>
    /// Parse existing JSON into a mutable object. An empty/whitespace file (or null,
    /// meaning the file does not exist) yields a fresh object. A <b>non-empty</b> file
    /// that is not a JSON object — invalid JSON (e.g. a JSONC <c>//</c> comment or
    /// trailing comma, which <see cref="JsonNode.Parse(string, JsonNodeOptions?, JsonDocumentOptions)"/>
    /// rejects) or a JSON value that is not an object — throws
    /// <see cref="ClientConfigException"/> rather than returning empty. Returning empty
    /// would silently discard the user's unrelated keys and violate the surgical-merge
    /// guarantee, so the write path aborts instead of overwriting.
    /// </summary>
    private static JsonObject ParseObjectOrThrow(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new JsonObject();
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(content);
        }
        catch (JsonException ex)
        {
            throw new ClientConfigException(
                "Existing settings file is not valid JSON (note: JSON does not allow " +
                "comments or trailing commas). Refusing to overwrite it so your other " +
                $"settings are not lost. Fix or remove the file, then re-run. Parser said: {ex.Message}");
        }

        return node as JsonObject
            ?? throw new ClientConfigException(
                "Existing settings file is valid JSON but not a JSON object. Refusing to " +
                "overwrite it so your other settings are not lost. Fix or remove the file, then re-run.");
    }

    /// <summary>Resolve the target settings file for a scope.</summary>
    private static string ResolvePath(ConfigScope scope)
    {
#if DEBUG
        if (scope == ConfigScope.Global
            && Environment.GetEnvironmentVariable(
                "COPILOT_BRIDGE_TEST_CLAUDE_SETTINGS_PATH") is { Length: > 0 } testPath)
            return testPath;
#endif
        return scope switch
        {
            ConfigScope.Global => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".claude", "settings.json"),
            ConfigScope.Repo => Path.Combine(
                Environment.CurrentDirectory, ".claude", "settings.local.json"),
            _ => throw new System.ArgumentOutOfRangeException(nameof(scope), scope, "Unsupported scope."),
        };
    }
}
