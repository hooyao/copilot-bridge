using System.Diagnostics;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Hosting.ClientConfig;
using Xunit;

namespace CopilotBridge.UnitTests;

public sealed class GeminiTerminalConfigTests
{
    [Theory]
    [InlineData("gemini-cli", "GEMINI_CLI_HOME")]
    [InlineData("antigravity", "ANTIGRAVITY_APP_DATA_DIR")]
    public async Task Commands_preview_write_repeat_and_report_drift_without_printing_existing_secrets(
        string client, string homeKey)
    {
        var root = Directory.CreateTempSubdirectory("gemini-config-");
        try
        {
            var home = client == "gemini-cli" ? root.CreateSubdirectory(".gemini") : root;
            var settings = Path.Combine(home.FullName, "settings.json");
            var launcher = Path.Combine(home.FullName, OperatingSystem.IsWindows()
                ? "copilot-bridge.ps1" : "copilot-bridge.sh");
            const string original = """{"theme":"dark","unrelatedSecret":"secret-never-printed"}""";
            await File.WriteAllTextAsync(settings, original);

            var preview = await RunAsync(root.FullName, homeKey, "config", client, "--port", "18765", "--dry-run");
            Assert.Equal(0, preview.Exit);
            Assert.Contains("http://localhost:18765/gemini", preview.Text);
            Assert.DoesNotContain("secret-never-printed", preview.Text);
            Assert.False(File.Exists(launcher));
            Assert.Equal(original, await File.ReadAllTextAsync(settings));

            var apply = await RunAsync(root.FullName, homeKey, "config", client, "--port", "18765");
            Assert.Equal(0, apply.Exit);
            var launcherContent = await File.ReadAllTextAsync(launcher);
            Assert.DoesNotContain('\r', launcherContent);
            Assert.Contains(OperatingSystem.IsWindows()
                ? "$env:GOOGLE_GENAI_API_VERSION = 'v1beta'"
                : "export GOOGLE_GENAI_API_VERSION='v1beta'", launcherContent);
            var settingsContent = await File.ReadAllTextAsync(settings);
            if (client == "gemini-cli")
            {
                var merged = JsonNode.Parse(settingsContent)!;
                Assert.Equal("gemini-api-key", merged["security"]!["auth"]!["selectedType"]!.GetValue<string>());
                Assert.Equal("dark", merged["theme"]!.GetValue<string>());
                Assert.Equal(original, await File.ReadAllTextAsync(settings + ".bak"));
            }
            else
            {
                Assert.Equal(original, settingsContent);
                Assert.Contains("modelProvider", launcherContent);
            }

            var again = await RunAsync(root.FullName, homeKey, "config", client, "--port", "18765");
            Assert.True(again.Exit == 0, again.Text);
            Assert.Contains("Already up to date", again.Text);
            Assert.Equal(launcherContent, await File.ReadAllTextAsync(launcher));
            Assert.Equal(settingsContent, await File.ReadAllTextAsync(settings));

            var status = await RunAsync(root.FullName, homeKey, "config", "status", "--port", "18766");
            Assert.Equal(0, status.Exit);
            Assert.Contains($"[{client} / global] DRIFTED", status.Text);
            Assert.Contains("http://localhost:18766/gemini", status.Text);
            Assert.DoesNotContain("secret-never-printed", status.Text);
            Assert.Equal(launcherContent, await File.ReadAllTextAsync(launcher));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Malformed_existing_gemini_config_prevents_any_launcher_write()
    {
        var root = Directory.CreateTempSubdirectory("gemini-malformed-");
        try
        {
            var gemini = root.CreateSubdirectory(".gemini");
            var settings = Path.Combine(gemini.FullName, "settings.json");
            await File.WriteAllTextAsync(settings, """{"security":[]}""");
            var result = await RunAsync(root.FullName, "GEMINI_CLI_HOME", "config", "gemini-cli");

            Assert.NotEqual(0, result.Exit);
            Assert.Single(Directory.EnumerateFiles(gemini.FullName));
            Assert.Equal("""{"security":[]}""", await File.ReadAllTextAsync(settings));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<(int Exit, string Text)> RunAsync(string root, string homeKey, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment[homeKey] = root;
        start.ArgumentList.Add(typeof(GeminiTerminalConfigurator).Assembly.Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start bridge CLI.");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            await child.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
        return (child.ExitCode, (await stdout) + (await stderr));
    }
}
