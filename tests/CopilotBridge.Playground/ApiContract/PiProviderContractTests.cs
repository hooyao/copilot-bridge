using System.Diagnostics;
using CopilotBridge.Cli.Hosting.ClientConfig;
using Xunit;

namespace CopilotBridge.Playground.ApiContract;

[Trait("Category", "Integration")]
[Trait("Kind", "ApiContract")]
public sealed class PiProviderContractTests
{
    [Fact]
    public async Task Generated_native_provider_preserves_availability_and_refresh_contracts_in_real_Pi()
    {
        var package = Environment.GetEnvironmentVariable("PI_PACKAGE_DIRECTORY")
            ?? throw new InvalidOperationException("Set PI_PACKAGE_DIRECTORY to the installed @earendil-works/pi-coding-agent package directory (Pi 1.8 or later).");
        var directory = Directory.CreateTempSubdirectory("pi-native-provider-");
        try
        {
            var extension = Path.Combine(directory.FullName, "copilot-bridge.ts");
            await File.WriteAllTextAsync(extension, PiConfigurator.Extension(new BridgeConnection(19876)));
            var start = new ProcessStartInfo("node")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = directory.FullName,
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ApiContract", "PiProviderContract.mjs"));
            start.ArgumentList.Add(extension);
            start.ArgumentList.Add(package);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
            Assert.True(process.ExitCode == 0, await stdout + "\n" + await stderr);
            Assert.Contains("\"verdict\":\"PASS\"", await stdout);
        }
        finally { directory.Delete(recursive: true); }
    }
}
