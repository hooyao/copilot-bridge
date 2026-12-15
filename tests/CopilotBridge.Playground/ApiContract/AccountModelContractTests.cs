using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using CopilotBridge.Playground.Headless;
using CopilotBridge.Cli.Pipeline.Routing;
using Xunit;

namespace CopilotBridge.Playground;

[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ApiContract")]
public sealed class AccountModelContractTests
{
    [Fact]
    public async Task Carbon_Interactions_enforces_64000_output_tokens()
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        using var client = new PlaygroundClient(credential.Path);
        var body = JsonNode.Parse("""
            {"model":"gemini-4-carbon","store":false,"input":"Reply OK.","generation_config":{}}
            """)!;
        async Task VerifyAsync(JsonNode request)
        {
            Assert.Equal("gemini-4-carbon", request["model"]!.GetValue<string>());
            foreach (var limit in new[] { 64000, 64001, 65536 })
            {
                request["generation_config"]!["max_output_tokens"] = limit;
                var (status, data) = await client.TryRequestAsync(HttpMethod.Post, "/interactions", request.ToJsonString());
                if (limit == 64000)
                    Assert.Equal(HttpStatusCode.OK, status);
                else
                {
                    Assert.Equal(HttpStatusCode.BadRequest, status);
                    Assert.Contains("max_output_tokens exceeds the model token limit", data);
                }
            }
        }
        await VerifyAsync(body);
        Assert.Equal(64000, GeminiModels.CarbonMaxOutputTokens);
        if (Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_CARBON_REPLAY") is { } capture)
            await VerifyAsync(JsonNode.Parse(await File.ReadAllTextAsync(capture))!["body"]!);
    }

    [Fact]
    public async Task OpenAI_routes_preserve_legacy_tool_calls_embeddings_and_Grok_errors()
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough, CredentialSourceDirectory: credential.Path,
            CredentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            BridgeBinaryDirectory: Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY")));
        using var http = new HttpClient { BaseAddress = new Uri(bridge.BaseUrl) };
        async Task<string> PostAsync(string path, string json, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(path, content);
            var data = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{path}: {response.StatusCode} {data[..Math.Min(data.Length, 300)]}");
            return data;
        }

        string[] legacy =
        [
            "gpt-3.5-turbo", "gpt-3.5-turbo-0613", "gpt-4", "gpt-4-0613",
            "gpt-4-0125-preview", "gpt-4-o-preview", "gpt-4.1", "gpt-4.1-2025-04-14", "gpt-4o",
            "gpt-4o-2024-05-13", "gpt-4o-2024-08-06", "gpt-4o-2024-11-20",
            "gpt-4o-mini", "gpt-4o-mini-2024-07-18",
        ];
        foreach (var id in legacy)
        {
            var stream = await PostAsync("/openai/chat/completions", $$$"""
                {"model":"{{{id}}}","messages":[{"role":"user","content":"Call lookup to get the time."}],
                 "stream":true,"max_tokens":256,"tools":[{"type":"function","function":{"name":"lookup",
                 "description":"Get the time","parameters":{"type":"object","properties":{} } } }]}
                """);
            Assert.Contains("tool_calls", stream);
            Assert.Contains("lookup", stream);
            Assert.Contains("data: [DONE]", stream);
        }

        foreach (var id in new[] { "text-embedding-3-small", "text-embedding-3-small-inference", "text-embedding-ada-002" })
        {
            var result = await PostAsync("/openai/embeddings", $$"""{"model":"{{id}}","input":["hello"]}""");
            Assert.NotEmpty(JsonNode.Parse(result)!["data"]![0]!["embedding"]!.AsArray());
        }

        foreach (var effort in new[] { "minimal", "low", "medium", "high", "xhigh", "max" })
        {
            var grok = await PostAsync("/openai/responses", $$"""
                {"model":"grok-4.7","input":"Reply OK.","stream":true,"reasoning":{"effort":"{{effort}}"} }
                """);
            Assert.Contains("response.completed", grok);
        }
        const string rejected = """{"model":"grok-4.7","input":"Reply OK.","reasoning":{"effort":"none"},"stream":true}""";
        using var client = new PlaygroundClient(credential.Path);
        var (status, error) = await client.TryPostResponsesAsync(rejected);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(error, await PostAsync("/codex/responses", rejected, status));
    }

    [Theory]
    [InlineData("gemini-4-carbon", HttpStatusCode.BadRequest)]
    [InlineData("gemini-4-hydrogen", HttpStatusCode.OK)]
    public async Task Gemini_xhigh_contract_is_model_specific(string id, HttpStatusCode expected)
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        using var client = new PlaygroundClient(credential.Path);
        var (chat, reply) = await client.TryRequestAsync(HttpMethod.Post, "/chat/completions", $$"""
            {"model":"{{id}}","reasoning_effort":"xhigh","messages":[{"role":"user","content":"Reply OK."}]}
            """);
        Assert.Equal(expected, chat);
        if (chat == HttpStatusCode.BadRequest) Assert.Contains("invalid_reasoning_effort", reply);
        var (native, body) = await client.TryRequestAsync(HttpMethod.Post, "/interactions", $$"""
            {"model":"{{id}}","store":false,"input":"Reply OK.","generation_config":{"thinking_level":"xhigh"} }
            """);
        Assert.Equal(expected, native);
        if (native == HttpStatusCode.BadRequest) Assert.Contains("THINKING_LEVEL_XHIGH", body);
    }
}
