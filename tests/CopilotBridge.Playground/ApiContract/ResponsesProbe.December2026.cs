using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CopilotBridge.Playground.Contract;
using CopilotBridge.Playground.Headless;
using Xunit;

namespace CopilotBridge.Playground;

public partial class ResponsesProbe
{
    private const string Astra63 = "gpt-6.3-astra";

    [Theory]
    [InlineData("mai-code-2.1")]
    [InlineData("mai-code-2-flash")]
    public async Task December2026_MaiContracts_MatchSnapshotAndCatalog(string model)
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        using var client = new PlaygroundClient(credential.Path);
        var facts = await ProbeResponsesModelFactsAsync(client, model);
        var expected = ContractSnapshot.ReadOrNull(ResponsesSnapshotFile)!["models"]![model]!.AsObject();
        Assert.Empty(ContractSnapshot.Diff(expected, facts));
        AssertCatalogMatchesLive(new JsonObject { [model] = facts }, requireCompleteCatalog: false);
    }

    [Fact]
    public async Task December2026_AstraCandidateContract_MatchesLiveAndSnapshot()
    {
        using var client = new PlaygroundClient();
        var (status, body) = await client.TryPostResponsesAsync(LivenessBody(Astra63));
        Assert.True(WireAcceptance.IsAccepted(status, body, Astra63), WireAcceptance.ErrorMessage(body));

        var facts = await ProbeResponsesModelFactsAsync(client, Astra63);
        var expected = ContractSnapshot.ReadOrNull(ResponsesSnapshotFile)!["models"]![Astra63]!.AsObject();
        Assert.Empty(ContractSnapshot.Diff(expected, facts));
        AssertCatalogMatchesLive(new JsonObject { [Astra63] = facts }, requireCompleteCatalog: false);
    }

    [Fact]
    public Task December2026_AstraRealCodexBytes_RewriteBoundaries() =>
        AssertRealCodexRewriteBoundariesAsync(Astra63);

    // Direct Copilot rejects these documented OpenAI API choices. Confirm the
    // reason so a credential error cannot be mistaken for a protocol boundary.
    [Theory]
    [InlineData("""{"service_tier":"fast"}""", "service_tier is not supported")]
    [InlineData("""{"service_tier":"priority"}""", "service_tier is not supported")]
    [InlineData("""{"service_tier":"ultrafast"}""", "service_tier is not supported")]
    [InlineData("""{"background":true,"tools":[{"type":"clock"}],"reasoning":{"experimental":{"persistent":{"deadline":"24h"}}}}""",
        "background is not supported")]
    [InlineData("""{"tools":[{"type":"clock"}],"reasoning":{"experimental":{"persistent":{"deadline":"24h"}}}}""",
        "hosted clock requires persistent reasoning")]
    public async Task December2026_AstraPublicApiFeatureBoundaries(string requestFields, string reason)
    {
        using var client = new PlaygroundClient();
        var request = JsonNode.Parse(requestFields)!.AsObject();
        request["model"] = Astra63;
        request["input"] = "Reply exactly OK.";
        var (status, body) = await client.TryPostResponsesAsync(request.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(reason, WireAcceptance.ErrorMessage(body), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task December2026_AstraVideoClientCallAndFrameOutput_RoundTrip()
    {
        var source = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY")
            ?? throw new InvalidOperationException("Set the custom OAuth credential source directory.");
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CredentialSourceDirectory: source,
            CredentialStagingMode: CredentialStagingMode.CustomOAuthVersionFour));
        using var http = new HttpClient { BaseAddress = new Uri(bridge.BaseUrl) };

        var request = JsonNode.Parse("""
            {
              "model":"gpt-6.3-astra",
              "reasoning":{"effort":"low"},
              "store":false,
              "stream":true,
              "tools":[{"type":"video_read","execution":"client"}],
              "input":[{"type":"message","role":"user","content":[
                {"type":"input_video_reference","execution":"client","video_id":"squares"},
                {"type":"input_text","text":"Use video_read to inspect only the first frame at time 0, with fps 1 and resolution 128 by 128. After the tool result, reply with only its dominant color."}
              ]}]
            }
            """)!.AsObject();
        var first = await SendVideoRequestAsync(http, request);
        var call = Assert.Single(first, item => item["type"]?.GetValue<string>() == "video_read_call");
        Assert.Equal("client", call["execution"]?.GetValue<string>());
        Assert.Equal("squares", call["video_id"]?.GetValue<string>());
        var callId = call["call_id"]?.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(callId));

        // The frame color comes from image bytes. Its name never occurs in the
        // prompt or any tool argument.
        var frames = new JsonArray();
        var frameShape = call["frames"];
        var fps = frameShape?["fps"]?.GetValue<double>() ?? 1;
        var width = frameShape?["size"]?["width"]?.GetValue<int>() ?? 128;
        var height = frameShape?["size"]?["height"]?.GetValue<int>() ?? 128;
        var frameUrl = "data:image/png;base64," +
            Convert.ToBase64String(PngGen.SolidRgbPng(width, height, 255, 0, 0));
        var start = call["start_seconds"]!.GetValue<double>();
        var end = call["end_seconds"]!.GetValue<double>();
        for (var index = 0; start + index / fps < end; index++)
            frames.Add(new JsonObject { ["timestamp_seconds"] = start + index / fps, ["image_url"] = frameUrl });

        var input = request["input"]!.AsArray();
        foreach (var item in first)
            input.Add(item.DeepClone());
        input.Add(new JsonObject
        {
            ["type"] = "video_read_call_output",
            ["execution"] = "client",
            ["call_id"] = callId,
            ["status"] = "completed",
            ["output"] = new JsonObject { ["frames"] = frames },
        });

        var second = await SendVideoRequestAsync(http, request);
        var answer = string.Concat(second.Where(item => item["type"]?.GetValue<string>() == "message")
            .SelectMany(item => item["content"]!.AsArray())
            .Select(part => part?["text"]?.GetValue<string>()));
        Assert.Equal("red", answer.Trim().TrimEnd('.'), ignoreCase: true);
        _output.WriteLine($"Client video call {callId} relayed and frame color recognized: {answer}");
    }

    private static async Task<JsonObject[]> SendVideoRequestAsync(HttpClient client, JsonObject request)
    {
        using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/codex/responses", content);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, raw);
        var events = raw.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!.AsObject()).ToArray();
        Assert.Contains(events, item => item["type"]?.GetValue<string>() == "response.completed");
        return events.Where(item => item["type"]?.GetValue<string>() == "response.output_item.done")
            .Select(item => item["item"]!.AsObject()).ToArray();
    }
}
