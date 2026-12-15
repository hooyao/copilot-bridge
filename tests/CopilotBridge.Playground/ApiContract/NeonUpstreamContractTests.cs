using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using CopilotBridge.Playground.Headless;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground;

[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ApiContract")]
public sealed class NeonUpstreamContractTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Chat_Completions_effort_and_terminal_usage_match_the_documented_Neon_contract()
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        using var client = new PlaygroundClient(credential.Path);
        var chat = LoadSnapshot()["chat_completions"]!;
        var accepted = chat["accepted_effort"]!.AsArray().Select(item => item!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
        var rejected = chat["rejected_effort"]!.AsArray().Select(item => item!.GetValue<string>());
        var efforts = accepted.Concat(rejected).Cast<string?>().Append(null);
        var statuses = await Task.WhenAll(efforts.Select(async effort =>
        {
            var body = Parse("""
                {"model":"gemini-4-neon","messages":[{"role":"system","content":"Answer concisely."},
                   {"role":"user","content":"Reply OK."}],"max_tokens":512,"stream":true,"stream_options":{"include_usage":true}}
                """);
            if (effort is not null) body["reasoning_effort"] = effort;
            return (Effort: effort, Reply: await client.TryRequestAsync(
                HttpMethod.Post, "/chat/completions", body.ToJsonString()));
        }));
        foreach (var (effort, (status, body)) in statuses)
        {
            output.WriteLine($"Chat effort={effort ?? "(omitted)"} HTTP {(int)status}");
            if (effort is null ? chat["omitted_effort_accepted"]!.GetValue<bool>() : accepted.Contains(effort))
            {
                Assert.Equal(HttpStatusCode.OK, status);
                var terminal = StreamObjects(body).Last(item =>
                    item["choices"] is JsonArray { Count: > 0 } choices && choices[0]?["finish_reason"] is not null);
                Assert.True(terminal["usage"]!["total_tokens"]!.GetValue<int>() > 0);
                Assert.Contains("data: " + chat["stream_terminal"]!.GetValue<string>(), body, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Equal("invalid_reasoning_effort", Parse(body)["error"]!["code"]!.GetValue<string>());
            }
        }
    }

    [Fact]
    public async Task Interactions_requires_replayed_thought_signature_for_parallel_local_calls()
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        using var client = new PlaygroundClient(credential.Path);
        var request = Parse("""
            {
              "model":"gemini-4-neon","store":false,
              "input":[{"type":"user_input","content":[{"type":"text","text":"Call the lookup tool twice in parallel, once for alpha and once for beta. Then report both results."}]}],
              "tools":[{"type":"function","name":"lookup","description":"Look up a value for a key","parameters":{
                "type":"object","properties":{"key":{"type":"string"}},"required":["key"]}}],
              "generation_config":{"thinking_level":"low","max_output_tokens":4096}
            }
            """);
        var (initialStatus, initialData) = await client.TryRequestAsync(HttpMethod.Post, "/interactions", request.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, initialStatus);
        var steps = Parse(initialData)["steps"]!.AsArray();
        Assert.Contains(steps, step => Kind(step) == "thought" && step?["signature"] is not null);
        var calls = steps.Where(step => Kind(step) == "function_call").ToArray();
        Assert.Equal(2, calls.Length);
        var history = request["input"]!.AsArray();
        foreach (var step in steps) history.Add(step?.DeepClone());
        for (var i = 0; i < calls.Length; i++)
        {
            history.Add((JsonNode)new JsonObject
            {
                ["type"] = "function_result",
                ["name"] = calls[i]!["name"]!.DeepClone(),
                ["call_id"] = calls[i]!["id"]!.DeepClone(),
                ["result"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"RESULT-{i}" }),
            });
        }
        var (signedStatus, signedData) = await client.TryRequestAsync(HttpMethod.Post, "/interactions", request.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, signedStatus);
        var answer = string.Join(" ", Parse(signedData)["steps"]!.AsArray()
            .Where(step => Kind(step) == "model_output")
            .SelectMany(step => step!["content"]!.AsArray())
            .Select(content => content?["text"]?.GetValue<string>()));
        Assert.Contains("RESULT-0", answer, StringComparison.Ordinal);
        Assert.Contains("RESULT-1", answer, StringComparison.Ordinal);

        request["input"] = new JsonArray(history.Where(step => Kind(step) != "thought")
            .Select(step => step?.DeepClone()).ToArray());
        var (unsignedStatus, unsignedData) = await client.TryRequestAsync(HttpMethod.Post, "/interactions", request.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, unsignedStatus);
        Assert.Contains("thought_signature", Parse(unsignedData)["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        output.WriteLine("Signed stateless replay returned both tool results. Omitting the thought step returned HTTP 400.");

        request["generation_config"]!["top_k"] = 64;
        var (topKStatus, topKData) = await client.TryRequestAsync(HttpMethod.Post, "/interactions", request.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, topKStatus);
        Assert.Contains("Unknown parameter 'top_k'", Parse(topKData)["error"]!["message"]!.GetValue<string>(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_Completions_replays_ordered_and_parallel_tool_history()
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        using var client = new PlaygroundClient(credential.Path);
        var request = Parse("""
            {
              "model":"gemini-4-neon","reasoning_effort":"low","parallel_tool_calls":true,"max_tokens":4096,
              "messages":[
                {"role":"system","content":"Use the provided tool when asked."},
                {"role":"user","content":"Say OK."},
                {"role":"assistant","content":"OK."},
                {"role":"system","content":"When multiple keys are requested, use one tool call per key."},
                {"role":"user","content":"Call tools__lookup for alpha and beta in parallel now. Then report both results."}
              ],
              "tools":[{"type":"function","function":{"name":"tools__lookup","description":"Look up a value for a key",
                "parameters":{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}}}]
            }
            """);
        var (firstStatus, firstData) = await client.TryRequestAsync(HttpMethod.Post, "/chat/completions", request.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var message = Parse(firstData)["choices"]![0]!["message"]!.AsObject();
        var calls = message["tool_calls"]!.AsArray();
        Assert.Equal(2, calls.Count);
        Assert.All(calls, call => Assert.Equal("tools__lookup", call!["function"]!["name"]!.GetValue<string>()));
        var messages = request["messages"]!.AsArray();
        var assistantIndex = messages.Count;
        messages.Add(message.DeepClone());
        for (var i = 0; i < calls.Count; i++)
        {
            messages.Add((JsonNode)new JsonObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = calls[i]!["id"]!.DeepClone(),
                ["content"] = $"RESULT-{i}",
            });
        }
        async Task CheckReplay()
        {
            var (status, data) = await client.TryRequestAsync(HttpMethod.Post, "/chat/completions", request.ToJsonString());
            Assert.Equal(HttpStatusCode.OK, status);
            var final = Parse(data)["choices"]![0]!["message"]!["content"]!.GetValue<string>();
            Assert.Contains("RESULT-0", final, StringComparison.Ordinal);
            Assert.Contains("RESULT-1", final, StringComparison.Ordinal);
        }
        await CheckReplay();
        messages[assistantIndex] = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = message["content"]?.DeepClone(),
            ["tool_calls"] = calls.DeepClone(),
        };
        await CheckReplay();

        var maxTokens = LoadSnapshot()["chat_completions"]!["accepted_max_tokens_values_probed"]!.AsArray();
        var sample = Parse("""{"model":"gemini-4-neon","messages":[{"role":"user","content":"Reply briefly with OK."}],"reasoning_effort":"low"}""");
        foreach (var max in maxTokens)
        {
            sample["max_tokens"] = max?.DeepClone();
            var (status, _) = await client.TryRequestAsync(HttpMethod.Post, "/chat/completions", sample.ToJsonString());
            Assert.Equal(HttpStatusCode.OK, status);
        }
    }

    [Theory]
    [InlineData("gemini-4-neon")]
    [InlineData("gemini-4-carbon")]
    [InlineData("gemini-4-hydrogen")]
    public async Task Native_Gemini_edge_lists_and_counts_a_tool_rich_buffered_request(string id)
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CredentialSourceDirectory: credential.Path,
            CredentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            BridgeBinaryDirectory: Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY")));
        using var http = new HttpClient { BaseAddress = new Uri(bridge.BaseUrl), Timeout = TimeSpan.FromMinutes(2) };
        const string listPath = "/gemini/v1beta/models";
        var modelPath = listPath + "/" + id;
        var list = Parse(await http.GetStringAsync(listPath));
        Assert.Single(list["models"]!.AsArray(), row => row!["name"]!.GetValue<string>() == "models/" + id);
        var model = Parse(await http.GetStringAsync(modelPath));
        Assert.Equal("models/" + id, model["name"]!.GetValue<string>());
        Assert.Contains(model["supportedGenerationMethods"]!.AsArray(), item => item!.GetValue<string>() == "countTokens");
        using var unknown = await http.GetAsync(listPath + "/gemini-unknown");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var request = Parse("""
            {
              "contents":[{"role":"user","parts":[{"text":"Reply with OK as text without invoking any tools."}]}],
              "systemInstruction":{"parts":[{"text":"Answer succinctly."}]},
              "tools":[{"functionDeclarations":[{"name":"inspect_file","description":"Inspect a local file.",
                "parameters":{"type":"OBJECT","properties":{"path":{"type":"STRING"}},"required":["path"]}}]}],
              "generationConfig":{"maxOutputTokens":256,"thinkingConfig":{"thinkingLevel":"LOW"}}
            }
            """);
        var minimal = Parse("""{"contents":[{"role":"user","parts":[{"text":"OK"}]}]}""");
        var simpleCount = await PostOkAsync(http, modelPath + ":countTokens", minimal);
        var richCount = await PostOkAsync(http, modelPath + ":countTokens",
            new JsonObject { ["generateContentRequest"] = request.DeepClone() });
        var generation = await PostOkAsync(http, modelPath + ":generateContent", request);
        var claudeCount = await PostOkAsync(http, "/cc/v1/messages/count_tokens", Parse($$$"""
            {"model":"{{{id}}}","system":[{"type":"text","text":"Answer succinctly."}],
              "messages":[{"role":"user","content":[{"type":"text","text":"Reply with OK as text without invoking any tools."}]}],
              "tools":[{"name":"inspect_file","description":"Inspect a local file.",
                "input_schema":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}}]}
            """));
        Assert.Equal(id, generation["modelVersion"]!.GetValue<string>());
        var simple = simpleCount["totalTokens"]!.GetValue<int>();
        var rich = richCount["totalTokens"]!.GetValue<int>();
        var actual = generation["usageMetadata"]!["promptTokenCount"]!.GetValue<int>();
        Assert.True(simple > 0);
        Assert.True(rich > simple);
        Assert.True(actual > simple);
        var claude = claudeCount["input_tokens"]!.GetValue<int>();
        Assert.True(claude > simple);
        Assert.Equal("STOP", generation["candidates"]![0]!["finishReason"]!.GetValue<string>());
        output.WriteLine($"Native Gemini token counts: simple={simple}, tool-rich estimate={rich}, Interactions billed prompt={actual}, Claude count={claude}.");

        var capped = Parse("""
            {"contents":[{"role":"user","parts":[{"text":"Write a paragraph explaining how apples grow. Use at least 100 words."}]}],
             "generationConfig":{"maxOutputTokens":2,"thinkingConfig":{"includeThoughts":false,"thinkingLevel":"LOW"}}}
            """);
        var cappedBuffered = await PostOkAsync(http, modelPath + ":generateContent", capped);
        using var cappedBody = new StringContent(capped.ToJsonString(), Encoding.UTF8, "application/json");
        using var stream = await http.PostAsync(modelPath + ":streamGenerateContent?alt=sse", cappedBody);
        var streamBody = await stream.Content.ReadAsStringAsync();
        Assert.True(stream.IsSuccessStatusCode, $"Native Gemini capped stream returned {(int)stream.StatusCode}.");
        var cappedStream = StreamObjects(streamBody).Last();
        foreach (var candidate in new[] { cappedBuffered, cappedStream })
        {
            Assert.Equal(id, candidate["modelVersion"]!.GetValue<string>());
            Assert.Contains(candidate["candidates"]![0]!["finishReason"]!.GetValue<string>(), new[] { "OTHER", "MAX_TOKENS" });
            Assert.Null(candidate["continuation_token"]);
        }
    }

    [Fact]
    public async Task Codex_official_projection_does_not_invent_a_Neon_picker_entry()
    {
        using var credential = await ImagesSdkTests.StageDirectCredentialAsync();
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CredentialSourceDirectory: credential.Path,
            CredentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo));
        using var http = new HttpClient { BaseAddress = new Uri(bridge.BaseUrl), Timeout = TimeSpan.FromMinutes(2) };

        var catalogue = Parse(await http.GetStringAsync("/codex/models?client_version=0.174.0-alpha.17"));
        var models = catalogue["models"]!.AsArray();

        Assert.NotEmpty(models);
        Assert.DoesNotContain(models, model => model?["slug"]?.GetValue<string>() == "gemini-4-neon");
    }

    private static async Task<JsonObject> PostOkAsync(HttpClient client, string path, JsonObject body)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(path, content);
        var result = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {result}");
        return Parse(result);
    }

    private static IEnumerable<JsonObject> StreamObjects(string sse) =>
        sse.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => Parse(line[6..]));

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private static string? Kind(JsonNode? step) => step?["type"]?.GetValue<string>();

    private static JsonObject LoadSnapshot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "docs", "copilot-neon-contract-snapshot.json");
            if (File.Exists(path)) return Parse(File.ReadAllText(path));
        }
        throw new FileNotFoundException("Could not find the reviewed Neon contract snapshot.");
    }
}
