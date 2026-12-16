using System.Text.Json.Nodes;
using CopilotBridge.Cli.Hosting.ClientConfig;
using Xunit;

namespace CopilotBridge.UnitTests;

public sealed class PiDefaultConfigTests
{
    [Theory]
    [InlineData("other", "stale", "a-live")]
    [InlineData("other", "z-live", "z-live")]
    [InlineData("copilot-bridge", "z-live", "z-live")]
    public void Successful_configuration_sets_a_real_bridge_default_and_preserves_unrelated_settings(
        string provider, string model, string expected)
    {
        var settings = new JsonObject
        {
            ["defaultProvider"] = provider, ["defaultModel"] = model,
            ["theme"] = "dark", ["defaultThinkingLevel"] = "high",
            ["custom"] = new JsonObject { ["preserve"] = true },
        };
        var original = settings.ToJsonString();
        var plan = Plan(settings, original, new JsonArray(new JsonObject { ["id"] = "z-live" }, new JsonObject { ["id"] = "a-live" }));
        Assert.Equal(0, plan.CompletionExitCode);
        var result = JsonNode.Parse(plan.Companion!.NewContent)!;
        Assert.Equal("copilot-bridge", result["defaultProvider"]!.GetValue<string>());
        Assert.Equal(expected, result["defaultModel"]!.GetValue<string>());
        Assert.Equal("dark", result["theme"]!.GetValue<string>());
        Assert.Equal("high", result["defaultThinkingLevel"]!.GetValue<string>());
        Assert.True(result["custom"]!["preserve"]!.GetValue<bool>());
        Assert.Contains("pi.registerProvider(provider)", plan.NewContent);
        Assert.Contains("apiKey: localKey", plan.NewContent);
        var repeated = Plan(result.AsObject(), plan.Companion.NewContent,
            new JsonArray(new JsonObject { ["id"] = "a-live" }, new JsonObject { ["id"] = "z-live" }), plan.NewContent);
        Assert.True(repeated.IsNoOp);
    }

    [Fact]
    public void An_unavailable_or_empty_catalog_still_installs_the_extension_but_reports_incomplete_defaults()
    {
        foreach (var catalog in new JsonArray?[] { null, new() })
        {
            var settings = JsonNode.Parse("""{"defaultProvider":"other","defaultModel":"stale","theme":"dark"}""")!.AsObject();
            var plan = Plan(settings, settings.ToJsonString(), catalog);
            Assert.Equal(1, plan.CompletionExitCode);
            Assert.Contains("unresolved", string.Join(" ", plan.Summary));
            Assert.Contains("/pi/models", plan.NewContent);
            var updated = JsonNode.Parse(plan.Companion!.NewContent)!;
            Assert.Equal("copilot-bridge", updated["defaultProvider"]!.GetValue<string>());
            Assert.Null(updated["defaultModel"]);
        }
    }

    [Fact]
    public void An_unavailable_catalog_preserves_a_previous_bridge_model_without_claiming_verified_success()
    {
        var settings = JsonNode.Parse("""{"defaultProvider":"copilot-bridge","defaultModel":"previous-model"}""")!.AsObject();
        var plan = Plan(settings, settings.ToJsonString(), null);
        Assert.Equal(1, plan.CompletionExitCode);
        Assert.Equal("previous-model", JsonNode.Parse(plan.Companion!.NewContent)!["defaultModel"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Concurrent_settings_changes_are_preserved_and_roll_back_the_extension(bool existed)
    {
        var directory = Directory.CreateTempSubdirectory("pi-config-concurrent-");
        try
        {
            var extension = Path.Combine(directory.FullName, "copilot-bridge.ts");
            var settingsPath = Path.Combine(directory.FullName, "settings.json");
            const string originalExtension = "// Managed by copilot-bridge config pi\n// prior\n";
            File.WriteAllText(extension, originalExtension);
            var original = existed ? "{\"theme\":\"dark\"}" : null;
            if (original is not null) File.WriteAllText(settingsPath, original);
            var plan = PiConfigurator.BuildPlan(new(18765), ConfigScope.Global, extension, originalExtension,
                settingsPath, original, new JsonObject(), new JsonArray(new JsonObject { ["id"] = "live" }));
            const string concurrent = "{\"theme\":\"user-saved-while-discovery-pending\"}";
            File.WriteAllText(settingsPath, concurrent);
            Assert.Throws<ClientConfigException>(() => new PiConfigurator().Apply(plan));
            Assert.Equal(concurrent, File.ReadAllText(settingsPath));
            Assert.Equal(originalExtension, File.ReadAllText(extension));
            Assert.False(File.Exists(settingsPath + ".bak"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("http://localhost:9000/openai", "openai-responses")]
    [InlineData("http://localhost:8765/other", "openai-responses")]
    [InlineData("http://localhost:8765/openai", "custom-api")]
    public void Customized_static_model_routes_are_never_deleted(string url, string api)
    {
        var original = new JsonObject { ["providers"] = new JsonObject { ["copilot-bridge"] = new JsonObject
        {
            ["name"] = "Copilot Bridge", ["apiKey"] = "copilot-bridge-local",
            ["baseUrl"] = "http://localhost:8765/openai", ["models"] = new JsonArray(new JsonObject
            { ["id"] = "gpt-6.3-astra", ["api"] = api, ["baseUrl"] = url,
              ["compat"] = new JsonObject { ["supportsStrictMode"] = false, ["supportsLongCacheRetention"] = false } }),
        } } }.ToJsonString();
        Assert.Throws<ClientConfigException>(() => PiConfigurator.MigrateStaticModels(ConfigScope.Global, "models.json", original));
    }

    [Fact]
    public void Settings_write_failure_restores_the_original_extension()
    {
        var directory = Directory.CreateTempSubdirectory("pi-config-rollback-");
        try
        {
            var extension = Path.Combine(directory.FullName, "copilot-bridge.ts");
            const string original = "// Managed by copilot-bridge config pi\n// prior\n";
            File.WriteAllText(extension, original);
            var blocked = Path.Combine(directory.FullName, "blocked-parent");
            File.WriteAllText(blocked, "This file prevents a settings directory from being created.");
            var plan = PiConfigurator.BuildPlan(new(18765), ConfigScope.Global, extension, original,
                Path.Combine(blocked, "settings.json"), null, new JsonObject(), new JsonArray(new JsonObject { ["id"] = "live" }));
            Assert.ThrowsAny<IOException>(() => new PiConfigurator().Apply(plan));
            Assert.Equal(original, File.ReadAllText(extension));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void A_rollback_failure_does_not_skip_other_files_or_hide_the_original_write_error()
    {
        var directory = Directory.CreateTempSubdirectory("pi-rollback-errors-");
        try
        {
            var extension = Path.Combine(directory.FullName, "copilot-bridge.ts");
            var settingsPath = Path.Combine(directory.FullName, "settings.json");
            const string originalExtension = "// Managed by copilot-bridge config pi\n// prior\n";
            const string originalSettings = "{\"theme\":\"dark\"}";
            File.WriteAllText(extension, originalExtension);
            File.WriteAllText(settingsPath, originalSettings);
            var blocked = Path.Combine(directory.FullName, "blocked-parent");
            File.WriteAllText(blocked, "not a directory");
            var plan = PiConfigurator.BuildPlan(new(18765), ConfigScope.Global, extension, originalExtension,
                settingsPath, originalSettings, new JsonObject(), new JsonArray(new JsonObject { ["id"] = "live" }));
            plan = plan with { Companion = plan.Companion! with
            {
                Companion = new ConfigPlan("pi", ConfigScope.Global, Path.Combine(blocked, "models.json"), "{}", null, []),
            } };
            var configurator = new PiConfigurator(rollbackFile: (written, backup) =>
            {
                if (written.TargetPath == settingsPath) throw new IOException("Simulated settings restore failure.");
                File.Copy(backup!, written.TargetPath, overwrite: true);
            });
            var error = Assert.Throws<AggregateException>(() => configurator.Apply(plan));
            Assert.Equal(2, error.InnerExceptions.Count);
            Assert.IsAssignableFrom<IOException>(error.InnerExceptions[0]);
            Assert.Equal("Simulated settings restore failure.", error.InnerExceptions[1].Message);
            Assert.Equal(originalExtension, File.ReadAllText(extension));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static ConfigPlan Plan(JsonObject settings, string original, JsonArray? catalog, string? extension = null) =>
        PiConfigurator.BuildPlan(new(18765), ConfigScope.Global, "copilot-bridge.ts", extension, "settings.json", original, settings, catalog);

    [Fact]
    public void Static_bridge_migration_preserves_unrelated_providers_and_rejects_custom_conflicts()
    {
        const string original = """
            {"$schema":"keep","providers":{"copilot-bridge":{"name":"Copilot Bridge","apiKey":"copilot-bridge-local",
            "baseUrl":"http://localhost:8765/openai","models":[{"id":"gpt-6.3-astra","api":"openai-responses","baseUrl":"http://localhost:8765/openai",
            "compat":{"supportsStrictMode":false,"supportsLongCacheRetention":false}}]},
            "other":{"apiKey":"private-control","models":[{"id":"user-model"}]}}}
            """;
        var plan = PiConfigurator.MigrateStaticModels(ConfigScope.Global, "models.json", original)!;
        var root = JsonNode.Parse(plan.NewContent)!;
        Assert.Null(root["providers"]!["copilot-bridge"]);
        Assert.Equal("private-control", root["providers"]!["other"]!["apiKey"]!.GetValue<string>());
        Assert.Equal("keep", root["$schema"]!.GetValue<string>());
        Assert.Null(PiConfigurator.MigrateStaticModels(ConfigScope.Global, "models.json", plan.NewContent));
        Assert.Throws<ClientConfigException>(() => PiConfigurator.MigrateStaticModels(ConfigScope.Global, "models.json",
            original.Replace("copilot-bridge-local", "custom-user-key")));
        const string legacy = """
            {"providers":{"copilot-bridge-neon":{"baseUrl":"http://localhost:8765/pi/v1",
            "apiKey":"copilot-bridge-local","api":"openai-completions","models":[{"id":"gemini-4-neon"}]}}}
            """;
        var migrated = PiConfigurator.MigrateStaticModels(ConfigScope.Global, "models.json", legacy)!;
        Assert.Null(JsonNode.Parse(migrated.NewContent)!["providers"]!["copilot-bridge-neon"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_save_between_capture_and_publish_wins_without_losing_either_version(bool existed)
    {
        var directory = Directory.CreateTempSubdirectory("pi-publish-race-");
        try
        {
            var extension = Path.Combine(directory.FullName, "copilot-bridge.ts");
            var settingsPath = Path.Combine(directory.FullName, "settings.json");
            const string originalExtension = "// Managed by copilot-bridge config pi\n// prior\n";
            var original = existed ? "{\"theme\":\"dark\"}" : null;
            File.WriteAllText(extension, originalExtension);
            if (original is not null) File.WriteAllText(settingsPath, original);
            var plan = PiConfigurator.BuildPlan(new(18765), ConfigScope.Global, extension, originalExtension,
                settingsPath, original, new JsonObject(), new JsonArray(new JsonObject { ["id"] = "live" }));
            const string saved = "{\"theme\":\"saved-after-backup\"}";
            var configurator = new PiConfigurator(beforePublish: current =>
            {
                if (current.TargetPath == settingsPath) File.WriteAllText(settingsPath, saved);
            });
            Assert.ThrowsAny<IOException>(() => configurator.Apply(plan));
            Assert.Equal(saved, File.ReadAllText(settingsPath));
            Assert.Equal(originalExtension, File.ReadAllText(extension));
            if (existed) Assert.Equal(original, File.ReadAllText(settingsPath + ".bak"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("claude-sonnet-4.6", "openai-responses", false)]
    [InlineData("gpt-6.3-astra", "openai-responses", true)]
    [InlineData("unverified-model", "openai-responses", false)]
    public void Ambiguous_model_protocols_or_compatibility_are_not_migrated(string id, string api, bool strict)
    {
        var original = new JsonObject { ["providers"] = new JsonObject { ["copilot-bridge"] = new JsonObject
        {
            ["name"] = "Copilot Bridge", ["apiKey"] = "copilot-bridge-local", ["baseUrl"] = "http://localhost:8765/openai",
            ["models"] = new JsonArray(new JsonObject { ["id"] = id, ["api"] = api, ["baseUrl"] = "http://localhost:8765/openai",
                ["compat"] = new JsonObject { ["supportsStrictMode"] = strict, ["supportsLongCacheRetention"] = false } }),
        } } }.ToJsonString();
        Assert.Throws<ClientConfigException>(() => PiConfigurator.MigrateStaticModels(ConfigScope.Global, "models.json", original));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unix_configuration_is_private_before_publication_and_keeps_restrictive_permissions(bool existed)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("pi-private-config-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var original = existed ? "{\"private-control\":\"preserve\"}" : null;
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (original is not null)
            {
                File.WriteAllText(path, original);
                File.SetUnixFileMode(path, mode);
            }
            var plan = new ConfigPlan("pi", ConfigScope.Global, path, "{\"private-control\":\"updated\"}", original, []);
            PiConfigFileWriter.Write(plan, _ =>
            {
                var temporary = Assert.Single(Directory.GetFiles(directory.FullName, "settings.json.tmp-*"));
                if (!OperatingSystem.IsWindows()) Assert.Equal(mode, File.GetUnixFileMode(temporary));
            });
            Assert.Equal(mode, File.GetUnixFileMode(path));
            if (existed) Assert.Equal(mode, File.GetUnixFileMode(path + ".bak"));
        }
        finally { directory.Delete(recursive: true); }
    }
}
