namespace CopilotBridge.Cli.Hosting.ClientConfig;

internal sealed class PiConfigurator : IClientConfigurator
{
    private const string Marker = "// Managed by copilot-bridge config pi";
    public string ClientId => "pi";
    public IReadOnlyList<ConfigScope> SupportedScopes { get; } = [ConfigScope.Global];

    public async Task<ConfigPlan> PlanAsync(BridgeConnection connection, ConfigScope scope, CancellationToken ct)
    {
        var path = ConfigPath();
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        if (original is not null && !original.StartsWith(Marker + "\n", StringComparison.Ordinal))
            throw new ClientConfigException($"An unmanaged Pi extension already exists at {path}.");

        return new ConfigPlan(ClientId, scope, path, Extension(connection), original,
            [$"Live model catalog: {connection.PiModelsUrl}",
             "Run this bridge version, then restart Pi or run /reload and open /model.",
             "No Pi /login or API key is needed. Verify with pi --list-models copilot-bridge."]);
    }

    public string? Apply(ConfigPlan plan) => ConfigFileWriter.Write(plan);

    public ConfigState Read(BridgeConnection connection, ConfigScope scope)
    {
        var path = ConfigPath();
        var content = File.Exists(path) ? File.ReadAllText(path) : null;
        var managed = content?.StartsWith(Marker + "\n", StringComparison.Ordinal) == true;
        var current = content == Extension(connection);
        return new ConfigState(ClientId, scope, path, content is not null, managed,
            current ? connection.PiModelsUrl : null, connection.PiModelsUrl,
            managed && !current ? ["Run config pi to update the provider extension or port."] : []);
    }

    private static string Extension(BridgeConnection connection)
    {
        using var stream = typeof(PiConfigurator).Assembly.GetManifestResourceStream("CopilotBridge.PiProvider")
            ?? throw new ClientConfigException("Missing embedded Pi provider extension.");
        using var reader = new StreamReader(stream);
        return Marker + "\n" + reader.ReadToEnd().ReplaceLineEndings("\n")
            .Replace("__CATALOG_URL__", connection.PiModelsUrl, StringComparison.Ordinal)
            .Replace("__OPENAI_URL__", connection.CodexBaseUrl, StringComparison.Ordinal);
    }

    private static string ConfigPath()
    {
        var custom = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        var home = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        if (string.IsNullOrEmpty(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var directory = string.IsNullOrEmpty(custom)
            ? Path.Combine(home, ".pi", "agent")
            : custom;
        if (directory == "~")
            directory = home;
        else if (directory.StartsWith("~/", StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && directory.StartsWith("~\\", StringComparison.Ordinal)))
            directory = Path.Join(home, directory[2..]);
        directory = Path.GetFullPath(directory);
        return Path.Combine(directory, "extensions", "copilot-bridge.ts");
    }
}
