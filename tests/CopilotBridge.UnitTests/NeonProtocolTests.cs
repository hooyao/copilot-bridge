using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Hosting;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Adapters.ClaudeCode;
using CopilotBridge.Cli.Pipeline.Adapters.Codex;
using CopilotBridge.Cli.Pipeline.Adapters.Gemini;
using CopilotBridge.Cli.Pipeline.Routing;
using CopilotBridge.Cli.Pipeline.Strategies.ChatCompletions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CopilotBridge.UnitTests;

public sealed class NeonProtocolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Neon_Preserves_Non_Strict_Tools_And_Rejects_Unsupported_Strict_Guarantees(bool strict)
    {
        var claude = new MessagesRequest
        {
            Model = "gemini-4-neon", Messages = [], Tools = [new Tool { Name = "read", Strict = strict }],
        };
        var wire = Object("""{"model":"gemini-4-neon","input":[],"tools":[{"type":"function","name":"read"}]}""");
        wire["tools"]![0]!["strict"] = strict;
        var request = JsonSerializer.Deserialize(wire.ToJsonString(), JsonContext.Default.ResponsesRequest)!;
        var codex = await new ResponsesToIrInboundAdapter(NullLogger<ResponsesToIrInboundAdapter>.Instance)
            .AdaptAsync(request, new Dictionary<string, string>(), CancellationToken.None);
        foreach (var (input, isCodex) in new[] { (claude, false), (codex, true) })
        {
            if (strict)
                Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(input, isCodex));
            else
                Assert.False(ChatRequestBuilder.Build(input, isCodex).Body["tools"]![0]!["function"]!["strict"]!.GetValue<bool>());
        }
    }

    [Theory]
    [InlineData("behavior", "\"NON_BLOCKING\"")]
    [InlineData("response", """{"type":"OBJECT"}""")]
    [InlineData("responseJsonSchema", """{"type":"object"}""")]
    [InlineData("parameters", """{"type":"OBJECT"}""")]
    public void Native_Gemini_Rejects_Unsupported_Function_Options_And_Ambiguous_Schemas(string option, string value)
    {
        var request = Object("""
            {"contents":[],"tools":[{"functionDeclarations":[{"name":"read","parametersJsonSchema":{"type":"object"}}]}]}
            """);
        request["tools"]![0]!["functionDeclarations"]![0]![option] = JsonNode.Parse(value);
        Assert.Throws<GeminiRequestException>(() => GeminiInteractionRequest.Build(request, GeminiModels.Neon, stream: true));
    }

    [Fact]
    public async Task Neon_Forwards_Claude_And_Responses_Sampling_Controls()
    {
        var claude = JsonSerializer.Deserialize("""
            {"model":"gemini-4-neon","messages":[],"temperature":0.2,"top_p":0.6}
            """, JsonContext.Default.MessagesRequest)!;
        var request = JsonSerializer.Deserialize("""
            {"model":"gemini-4-neon","input":[],"temperature":0.2,"top_p":0.6}
            """, JsonContext.Default.ResponsesRequest)!;
        var codex = await new ResponsesToIrInboundAdapter(NullLogger<ResponsesToIrInboundAdapter>.Instance)
            .AdaptAsync(request, new Dictionary<string, string>(), CancellationToken.None);
        foreach (var (input, isCodex) in new[] { (claude, false), (codex, true) })
        {
            var wire = ChatRequestBuilder.Build(input, isCodex).Body;
            Assert.Equal(0.2, wire["temperature"]!.GetValue<double>());
            Assert.Equal(0.6, wire["top_p"]!.GetValue<double>());
        }
        Assert.DoesNotContain("top_p", JsonSerializer.Serialize(claude, JsonContext.Default.MessagesRequest));
    }

    [Theory]
    [InlineData("stop_sequences", """["STOPMARK"]""")]
    [InlineData("top_k", "1")]
    public void Neon_Rejects_Unsupported_Claude_Sampling_And_Stop_Controls(string property, string value)
    {
        var json = Object("""{"model":"gemini-4-neon","messages":[]}""");
        json[property] = JsonNode.Parse(value);
        var request = JsonSerializer.Deserialize(json.ToJsonString(), JsonContext.Default.MessagesRequest)!;
        Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(request, codex: false));
    }

    [Theory]
    [InlineData("stop", """["STOPMARK"]""")]
    [InlineData("top_k", "1")]
    [InlineData("top_p", "\"wrong type\"")]
    public async Task Neon_Rejects_Unsupported_Responses_Sampling_And_Stop_Controls(string property, string value)
    {
        var json = Object("""{"model":"gemini-4-neon","input":[]}""");
        json[property] = JsonNode.Parse(value);
        var request = JsonSerializer.Deserialize(json.ToJsonString(), JsonContext.Default.ResponsesRequest)!;
        var ir = await new ResponsesToIrInboundAdapter(NullLogger<ResponsesToIrInboundAdapter>.Instance)
            .AdaptAsync(request, new Dictionary<string, string>(), CancellationToken.None);
        Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(ir, codex: true));
    }

    [Theory]
    [InlineData("content_filter", "refusal", "content_filter")]
    [InlineData("length", "max_tokens", "max_output_tokens")]
    public void Neon_Reports_Incomplete_Turns_Without_Emitting_Partial_Tool_Calls(
        string finish, string claudeReason, string codexReason)
    {
        var request = new MessagesRequest
        {
            Model = "gemini-4-neon", Messages = [], Tools = [new Tool { Name = "read" }],
        };
        var tools = ChatToolCatalog.Build(request, default, false);
        var buffered = Object("""
            {"id":"turn","choices":[{"finish_reason":"placeholder","message":{
              "role":"assistant","tool_calls":[{"id":"call_partial","function":{"name":"read","arguments":"{"}}]}}]}
            """);
        buffered["choices"]![0]!["finish_reason"] = finish;
        var claude = new ChatResponse(request.Model, tools, codex: false).ConvertBuffered(buffered);
        Assert.Empty(claude["content"]!.AsArray());
        Assert.Equal(claudeReason, claude["stop_reason"]!.GetValue<string>());

        var bufferedIr = new ChatResponse(request.Model, tools, codex: true).ConvertBuffered(buffered);
        var codex = Object(Encoding.UTF8.GetString(BufferedAnthropicToResponses.TryTranslate(
            Encoding.UTF8.GetBytes(bufferedIr.ToJsonString()))!));
        Assert.Equal("incomplete", codex["status"]!.GetValue<string>());
        Assert.Equal(codexReason, codex["incomplete_details"]!["reason"]!.GetValue<string>());
        Assert.Empty(codex["output"]!.AsArray());

        var frame = Object("""
            {"id":"turn","choices":[{"finish_reason":"placeholder","delta":{
              "tool_calls":[{"index":0,"id":"call_partial","function":{"name":"read","arguments":"{"}}]}}]}
            """);
        frame["choices"]![0]!["finish_reason"] = finish;
        var stream = new AnthropicToResponsesStream(request.Model);
        var codexConverter = new ChatResponse(request.Model, tools, codex: true);
        var streaming = codexConverter.Accept(frame.ToJsonString()).Concat(codexConverter.Accept("[DONE]"))
            .SelectMany(stream.Translate).Concat(stream.Flush()).ToArray();
        Assert.DoesNotContain(streaming, item => item.EventType is "response.completed" or "response.output_item.done");
        var terminal = Assert.Single(streaming, item => item.EventType == "response.incomplete");
        Assert.Equal(codexReason, Object(terminal.Data)["response"]!["incomplete_details"]!["reason"]!.GetValue<string>());
    }

    [Fact]
    public void Native_Gemini_Reports_Safety_Termination_In_Both_Response_Shapes()
    {
        var terminal = Object("""{"status":"incomplete","incomplete_details":{"reason":"content_filter"},"steps":[]}""");
        var buffered = GeminiInteractionResponse.TranslateBuffered(terminal, GeminiModels.Neon);
        var streamed = new GeminiInteractionResponse(GeminiModels.Neon).Accept(new JsonObject
        {
            ["event_type"] = "interaction.completed",
            ["interaction"] = terminal.DeepClone(),
        });
        Assert.Equal("SAFETY", buffered["candidates"]![0]!["finishReason"]!.GetValue<string>());
        Assert.Equal("SAFETY", streamed!["candidates"]![0]!["finishReason"]!.GetValue<string>());
    }

    [Fact]
    public void Native_Gemini_Reports_Incomplete_Without_A_Provider_Reason_Or_Completed_Step()
    {
        var terminal = Object("""{"status":"incomplete","usage":{"total_tokens":2},"continuation_token":"hidden"}""");
        var buffered = GeminiInteractionResponse.TranslateBuffered(terminal, GeminiModels.Neon);
        Assert.Equal("OTHER", buffered["candidates"]![0]!["finishReason"]!.GetValue<string>());
        Assert.Empty(buffered["candidates"]![0]!["content"]!["parts"]!.AsArray());

        var relay = new GeminiInteractionResponse(GeminiModels.Neon);
        Assert.Null(relay.Accept(Object("""
            {"event_type":"step.start","index":0,"step":{"type":"function_call","id":"pending","name":"read","arguments":{}}}
            """)));
        var streamed = relay.Accept(new JsonObject
        {
            ["event_type"] = "interaction.completed",
            ["interaction"] = terminal.DeepClone(),
        });
        Assert.Equal("OTHER", streamed!["candidates"]![0]!["finishReason"]!.GetValue<string>());
        Assert.Null(streamed["candidates"]![0]!["content"]);
        Assert.DoesNotContain("continuation_token", streamed.ToJsonString());
        Assert.True(relay.Completed);
    }

    [Fact]
    public void Gemini_Normalizes_Schema_Types_Without_Editing_Examples_Or_Defaults()
    {
        var request = Object("""
            {"contents":[{"role":"user","parts":[{"text":"Reply OK."}]}],
             "tools":[{"functionDeclarations":[{"name":"inspect_file","parameters":{
                "type":"OBJECT","properties":{"payload":{"type":"ARRAY","items":{"type":"OBJECT",
                "properties":{"type":{"type":"STRING"}}}}},
                "default":{"type":"KEEP_DEFAULT"},"example":{"type":"KEEP_EXAMPLE"},
                "enum":[{"type":"KEEP_ENUM"}],"const":{"type":"KEEP_CONST"}}}]}]}
            """);
        var schema = GeminiInteractionRequest.Build(request, GeminiModels.Neon, stream: true)["tools"]![0]!["parameters"]!;
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        Assert.Equal("array", schema["properties"]!["payload"]!["type"]!.GetValue<string>());
        Assert.Equal("string", schema["properties"]!["payload"]!["items"]!["properties"]!["type"]!["type"]!.GetValue<string>());
        Assert.Equal("KEEP_DEFAULT", schema["default"]!["type"]!.GetValue<string>());
        Assert.Equal("KEEP_EXAMPLE", schema["example"]!["type"]!.GetValue<string>());
        Assert.Equal("KEEP_ENUM", schema["enum"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("KEEP_CONST", schema["const"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Claude_ToolSchema_Keeps_Additional_Root_Keywords()
    {
        var request = JsonSerializer.Deserialize("""
            {"model":"gemini-4-neon","messages":[],"tools":[{"name":"read","input_schema":{
                "type":"object","properties":{"path":{"type":"string"}},"required":["path"],
                "additionalProperties":false,"$defs":{"local":{"type":"string"}}}}]}
            """, JsonContext.Default.MessagesRequest)!;
        var schema = ChatRequestBuilder.Build(request, codex: false).Body["tools"]![0]!["function"]!["parameters"]!;
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        Assert.Equal("string", schema["$defs"]!["local"]!["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("previous_response_id", "\"resp_previous\"")]
    [InlineData("conversation", "\"conv_session\"")]
    [InlineData("background", "true")]
    [InlineData("store", "true")]
    [InlineData("reasoning", """{"summary":"detailed"}""")]
    [InlineData("reasoning", """{"context":"current_turn"}""")]
    public async Task Neon_Rejects_Unsupported_Responses_State_And_Reasoning_Options(string property, string value)
    {
        var json = Object("""{"model":"gemini-4-neon","input":[]}""");
        json[property] = JsonNode.Parse(value);
        var request = JsonSerializer.Deserialize(json.ToJsonString(), JsonContext.Default.ResponsesRequest)!;
        var ir = await new ResponsesToIrInboundAdapter(NullLogger<ResponsesToIrInboundAdapter>.Instance)
            .AdaptAsync(request, new Dictionary<string, string>(), CancellationToken.None);
        Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(ir, codex: true));
    }

    [Theory]
    [InlineData("""{"type":"enabled","budget_tokens":1024}""")]
    [InlineData("""{"type":"disabled"}""")]
    [InlineData("""{"type":"adaptive","display":"summarized"}""")]
    public void Neon_Rejects_Unsupported_Claude_Thinking_Overrides(string thinking)
    {
        var json = Object("""{"model":"gemini-4-neon","messages":[]}""");
        json["thinking"] = JsonNode.Parse(thinking);
        var request = JsonSerializer.Deserialize(json.ToJsonString(), JsonContext.Default.MessagesRequest)!;
        Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(request, codex: false));
    }

    [Theory]
    [InlineData(true, "auto")]
    [InlineData(false, "none")]
    public void Gemini_Thought_Summaries_Follow_The_Request_And_Keep_Signatures_On_Output(
        bool includeThoughts, string upstreamMode)
    {
        var request = Object("""{"contents":[],"generationConfig":{"thinkingConfig":{}}}""");
        request["generationConfig"]!["thinkingConfig"]!["includeThoughts"] = includeThoughts;
        var translated = GeminiInteractionRequest.Build(request, GeminiModels.Neon, stream: true);
        Assert.Equal(upstreamMode, translated["generation_config"]!["thinking_summaries"]!.GetValue<string>());

        var relay = new GeminiInteractionResponse(GeminiModels.Neon, includeThoughts);
        relay.Accept(Object("""{"event_type":"step.start","index":0,"step":{"type":"thought"}}"""));
        var streamed = relay.Accept(Object("""
            {"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"Reviewing the inputs."}}}
            """));
        if (includeThoughts)
        {
            var part = streamed!["candidates"]![0]!["content"]!["parts"]![0]!;
            Assert.True(part["thought"]!.GetValue<bool>());
            Assert.Equal("Reviewing the inputs.", part["text"]!.GetValue<string>());
            Assert.Null(part["thoughtSignature"]);
        }
        else
        {
            Assert.Null(streamed);
        }

        var buffered = GeminiInteractionResponse.TranslateBuffered(Object("""
            {"status":"completed","steps":[
                {"type":"thought","signature":"local-state","summary":[{"type":"text","text":"Reviewing the inputs."}]},
                {"type":"model_output","content":[{"type":"text","text":"Done."}]}]}
            """), GeminiModels.Neon, includeThoughts);
        var parts = buffered["candidates"]![0]!["content"]!["parts"]!.AsArray();
        Assert.Equal(includeThoughts ? 2 : 1, parts.Count);
        if (includeThoughts) Assert.True(parts[0]!["thought"]!.GetValue<bool>());
        Assert.Equal("local-state", parts[^1]!["thoughtSignature"]!.GetValue<string>());
        Assert.Equal("Done.", parts[^1]!["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("toolConfig", """{"functionCallingConfig":{"mode":"NONE"}}""")]
    [InlineData("toolConfig", """{"functionCallingConfig":{"mode":"ANY"}}""")]
    [InlineData("toolConfig", """{"functionCallingConfig":{"mode":"AUTO","allowedFunctionNames":["read"]}}""")]
    [InlineData("generationConfig", """{"stopSequences":["end"]}""")]
    [InlineData("generationConfig", """{"responseMimeType":"application/json"}""")]
    [InlineData("generationConfig", """{"responseSchema":{"type":"object"}}""")]
    [InlineData("generationConfig", """{"responseJsonSchema":{"type":"object"}}""")]
    [InlineData("generationConfig", """{"thinkingConfig":{"thinkingBudget":32}}""")]
    [InlineData("safetySettings", """[{"category":"HARM_CATEGORY_HARASSMENT","threshold":"BLOCK_ONLY_HIGH"}]""")]
    public void Explicit_unsupported_Gemini_constraints_are_rejected(string property, string value)
    {
        var request = Object("""{"contents":[{"role":"user","parts":[{"text":"Reply OK."}]}]}""");
        request[property] = JsonNode.Parse(value);
        Assert.Throws<GeminiRequestException>(() => GeminiInteractionRequest.Build(request, GeminiModels.Neon, stream: true));
    }

    [Fact]
    public void Gemini_accepts_neutral_tool_and_generation_defaults()
    {
        var request = Object("""
            {"model":"models/gemini-4-neon","contents":[{"role":"user","parts":[{"text":"Reply OK."}]}],
             "safetySettings":[],
             "toolConfig":{"functionCallingConfig":{"mode":"AUTO","allowedFunctionNames":[]}},
             "generationConfig":{"stopSequences":[],"responseMimeType":"text/plain","candidateCount":1}}
            """);
        var result = GeminiInteractionRequest.Build(request, GeminiModels.Neon, stream: true);
        Assert.NotNull(result["input"]);
        Assert.Null(result["generation_config"]);
    }

    [Fact]
    public async Task Structured_output_is_rejected_for_Claude_and_Codex_before_building_chat()
    {
        var claude = new MessagesRequest
        {
            Model = "gemini-4-neon", Messages = [], OutputConfig = new OutputConfig { Format = new JsonOutputFormat() },
        };
        Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(claude, codex: false));
        var codex = JsonSerializer.Deserialize("""
            {"model":"gemini-4-neon","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"Reply OK."}]}],
             "text":{"format":{"type":"json_schema","name":"answer","schema":{"type":"object"}}}}
            """, JsonContext.Default.ResponsesRequest)!;
        var ir = await new ResponsesToIrInboundAdapter(NullLogger<ResponsesToIrInboundAdapter>.Instance)
            .AdaptAsync(codex, new Dictionary<string, string>(), CancellationToken.None);
        Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(ir, codex: true));
    }

    [Fact]
    public void Claude_parallel_tool_restriction_is_forwarded_and_enforced_at_the_response_edge()
    {
        var request = new MessagesRequest
        {
            Model = "gemini-4-neon", Messages = [], Tools = [new Tool { Name = "read" }],
            ToolChoice = new ToolChoiceAuto { DisableParallelToolUse = true },
        };
        var translated = ChatRequestBuilder.Build(request, codex: false);
        Assert.False(translated.Body["parallel_tool_calls"]!.GetValue<bool>());
        var stream = new ChatResponse(request.Model, translated.Tools, codex: false, allowParallelTools: false);
        var frame = """
            {"id":"turn","choices":[{"index":0,"finish_reason":"tool_calls","delta":{"tool_calls":[
            {"index":0,"id":"call_a","function":{"name":"read","arguments":"{}"}},
            {"index":1,"id":"call_b","function":{"name":"read","arguments":"{}"}}]}}]}
            """;
        Assert.DoesNotContain(stream.Accept(frame), item => item.EventType == "content_block_start");
        var failure = Assert.Throws<UpstreamResponseFailedException>(() => stream.Accept("[DONE]").ToArray());
        Assert.Equal("parallel_neon_tool_calls_disallowed", failure.Code);
        Assert.False(stream.Completed);
    }

    [Theory]
    [InlineData("gemini-4-carbon", 65536, 64000)]
    [InlineData("gemini-4-carbon", 512, 512)]
    [InlineData("gemini-4-hydrogen", 65536, 65536)]
    public void Native_generation_respects_the_selected_models_output_ceiling(string id, int requested, int expected)
    {
        var input = Object("""{"contents":[{"role":"user","parts":[{"text":"OK"}]}],"generationConfig":{}}""");
        input["generationConfig"]!["maxOutputTokens"] = requested;
        var request = GeminiInteractionRequest.Build(input, id, stream: true);
        Assert.Equal(expected, request["generation_config"]!["max_output_tokens"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("gemini-4-carbon")]
    [InlineData("gemini-4-hydrogen")]
    public void Native_Gemini_preserves_path_model_through_count_and_each_response_format(string id)
    {
        var request = Object("""{"contents":[{"parts":[{"text":"OK"}]}]}""");
        request["model"] = "models/" + id;
        var interaction = GeminiInteractionRequest.Build(request, id, stream: false);
        Assert.Equal(id, interaction["model"]!.GetValue<string>());
        Assert.Equal(id, GeminiTokenCount.Build(interaction)["model"]!.GetValue<string>());
        var reply = Object("""{"status":"completed","steps":[]}""");
        Assert.Equal(id, GeminiInteractionResponse.TranslateBuffered(reply, id)["modelVersion"]!.GetValue<string>());
        var frame = new GeminiInteractionResponse(id).Accept(new JsonObject
        {
            ["event_type"] = "interaction.completed", ["interaction"] = reply,
        });
        Assert.Equal(id, frame!["modelVersion"]!.GetValue<string>());
        request["model"] = "models/gemini-4-neon";
        Assert.Throws<GeminiRequestException>(() => GeminiInteractionRequest.Build(request, id, stream: true));
    }

    [Theory]
    [InlineData("gemini-4-carbon")]
    [InlineData("gemini-4-hydrogen")]
    [InlineData("gemini-4-neon")]
    public void Route_planner_recognizes_exact_Gemini_models_and_honors_location_rewrites(string model)
    {
        var routes = Options.Create(new RoutesConfig
        {
            Locations =
            [
                new RouteLocation
                {
                    When = new MatchExpression { Model = "claude-opus-5.5" },
                    Use = new LocationUse
                    {
                        Model = "gemini-4-neon",
                        EffortMap = new Dictionary<string, string> { ["max"] = "xhigh" },
                    },
                },
            ],
        });
        var planner = new ModelRoutePlanner(new CopilotModelRegistry(), new ModelProfileCatalog(),
            new CodexModelProfileCatalog(), routes, Options.Create(new OutboundBetaPolicyOptions()),
            NullLogger<ModelRoutePlanner>.Instance, NullLogger<ModelRouteResolverLog>.Instance,
            NullLogger<ProfileAdjusterLog>.Instance);
        var direct = RouteContext(model, "medium");
        var aliased = RouteContext("claude-opus-5-5", "max");

        Assert.Equal("/chat/completions", planner.Plan(direct).Endpoint);
        Assert.Equal(model, direct.Request.Body.Model);
        var chat = ChatRequestBuilder.Build(direct.Request.Body, codex: false);
        Assert.Equal(model, chat.Body["model"]!.GetValue<string>());
        var extra = RouteContext(model, "xhigh");
        if (model == "gemini-4-carbon")
            Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(extra.Request.Body, codex: false));
        else
            Assert.Equal("xhigh", ChatRequestBuilder.Build(extra.Request.Body, codex: false).Effort);
        Assert.Equal("claude-opus-5.5", CopilotModelRegistry.Normalize(aliased.Request.Body.Model));
        Assert.Equal("claude-opus-5.5", Assert.Single(routes.Value.Locations).When.Model);
        Assert.Equal("gemini-4-neon", planner.Plan(aliased).ModelId);
        Assert.Equal("xhigh", aliased.Request.Body.OutputConfig!.Effort);
        Assert.Throws<UnknownModelException>(() => planner.Plan(RouteContext("gemini-4-neon-preview", "low")));
        Assert.Equal("/responses", planner.Plan(RouteContext("gpt-6.2-sol", "low")).Endpoint);
    }

    [Fact]
    public void Google_function_history_preserves_signature_and_correlates_parallel_results()
    {
        var request = Object("""
            {
              "contents": [
                {"role":"user","parts":[{"text":"Read A and B."}]},
                {"role":"model","parts":[
                  {"thoughtSignature":"opaque","functionCall":{"id":"call_a","name":"read","args":{"Path":"A"}}},
                  {"functionCall":{"id":"call_b","name":"read","args":{"Path":"B"}}}
                ]},
                {"role":"model","parts":[
                  {"functionResponse":{"id":"call_a","name":"read","response":{"output":"first"}}},
                  {"functionResponse":{"id":"call_b","name":"read","response":{"output":"second"}}}
                ]}
              ]
            }
            """);

        var interaction = GeminiInteractionRequest.Build(request, GeminiModels.Neon, stream: true);

        Assert.False(interaction["store"]!.GetValue<bool>());
        var history = interaction["input"]!.AsArray();
        Assert.Equal(new[] { "user_input", "thought", "function_call", "function_call", "function_result", "function_result" },
            history.Select(step => step!["type"]!.GetValue<string>()));
        Assert.Equal("opaque", history[1]!["signature"]!.GetValue<string>());
        Assert.Equal("A", history[2]!["arguments"]!["Path"]!.GetValue<string>());
        Assert.Equal("call_a", history[4]!["call_id"]!.GetValue<string>());
        Assert.Equal("call_b", history[5]!["call_id"]!.GetValue<string>());

        request["contents"]![2]!["parts"]![0]!["functionResponse"]!["id"] = "foreign";
        Assert.Throws<GeminiRequestException>(() => GeminiInteractionRequest.Build(request, GeminiModels.Neon, stream: true));
    }

    [Fact]
    public void Interactions_stream_flushes_a_complete_signed_call_and_one_usage_update()
    {
        var relay = new GeminiInteractionResponse(GeminiModels.Neon);
        var data = new[]
        {
            """{"event_type":"interaction.created","interaction":{"id":"turn_1"}}""",
            """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
            """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"opaque"}}""",
            """{"event_type":"step.stop","index":0}""",
            """{"event_type":"step.start","index":1,"step":{"type":"function_call","id":"call_read","name":"read","arguments":{}}}""",
            """{"event_type":"step.delta","index":1,"delta":{"type":"arguments_delta","arguments":"{\"Path\":"}}""",
            """{"event_type":"step.delta","index":1,"delta":{"type":"arguments_delta","arguments":"\"A\"}"}}""",
            """{"event_type":"step.stop","index":1}""",
            """{"event_type":"interaction.completed","interaction":{"status":"requires_action","usage":{"total_input_tokens":13,"total_output_tokens":8,"total_thought_tokens":3,"total_tokens":24}}}""",
        };

        var results = data.Select(frame => relay.Accept(Object(frame))).OfType<JsonObject>().ToArray();

        Assert.Equal(2, results.Length);
        var part = results[0]["candidates"]![0]!["content"]!["parts"]![0]!;
        Assert.Equal("opaque", part["thoughtSignature"]!.GetValue<string>());
        Assert.Equal("call_read", part["functionCall"]!["id"]!.GetValue<string>());
        Assert.Equal("A", part["functionCall"]!["args"]!["Path"]!.GetValue<string>());
        Assert.Equal("STOP", results[1]["candidates"]![0]!["finishReason"]!.GetValue<string>());
        Assert.Equal(24, results[1]["usageMetadata"]!["totalTokenCount"]!.GetValue<long>());
        Assert.True(relay.Completed);
    }

    [Fact]
    public void An_incomplete_Interactions_response_cannot_finish_with_an_open_step()
    {
        var relay = new GeminiInteractionResponse(GeminiModels.Neon);
        _ = relay.Accept(Object("""{"event_type":"step.start","index":0,"step":{"type":"model_output"}}"""));
        Assert.Throws<UpstreamResponseFailedException>(() => relay.Accept(
            Object("""{"event_type":"interaction.completed","interaction":{"status":"completed"}}""")));
        Assert.False(relay.Completed);
    }

    [Fact]
    public async Task Codex_desktop_grammar_and_namespace_survive_shared_chat_translation()
    {
        var request = JsonSerializer.Deserialize("""
            {
              "model":"gemini-4-neon","stream":true,"reasoning":{"effort":"low"},
              "input":[
                {"type":"additional_tools","id":"available","role":"developer","tools":[
                  {"type":"namespace","name":"functions","tools":[{"type":"custom","name":"exec","description":"Execute code","format":{"type":"text"}}]},
                  {"type":"namespace","name":"collaboration","tools":[{"type":"function","name":"list_agents","parameters":{"type":"object"}}]}
                ]},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"Read this file."}]},
                {"type":"reasoning","id":"rs_summary","summary":[{"type":"summary_text","text":"Foreign model reasoning"}]},
                {"type":"custom_tool_call","call_id":"call_previous","id":"ctc_previous","namespace":"functions","name":"exec","input":"console.log(17);"},
                {"type":"custom_tool_call_output","call_id":"call_previous","output":"17"},
                {"type":"reasoning","id":"rs_id_only","summary":[]}
              ]
            }
            """, JsonContext.Default.ResponsesRequest)!;
        var ir = await new ResponsesToIrInboundAdapter(NullLogger<ResponsesToIrInboundAdapter>.Instance)
            .AdaptAsync(request, new Dictionary<string, string>(), CancellationToken.None);
        var result = ChatRequestBuilder.Build(ir, codex: true);
        var tools = result.Body["tools"]!.AsArray();
        var history = result.Body["messages"]!.AsArray();
        Assert.Equal(3, history.Count);
        Assert.DoesNotContain("Foreign model reasoning", result.Body.ToJsonString());
        var priorCall = history[1]!["tool_calls"]![0]!;
        var alias = priorCall["function"]!["name"]!.GetValue<string>();
        Assert.Equal(tools[0]!["function"]!["name"]!.GetValue<string>(), alias);
        Assert.Equal("console.log(17);", Object(priorCall["function"]!["arguments"]!.GetValue<string>())["input"]!.GetValue<string>());
        Assert.Equal("call_previous", history[2]!["tool_call_id"]!.GetValue<string>());

        var converter = new ChatResponse("gemini-4-neon", result.Tools, codex: true);
        var frame = Object("""
            {"id":"turn","choices":[{"index":0,"finish_reason":"tool_calls",
               "delta":{"tool_calls":[{"index":0,"id":"call_new","function":{"name":"placeholder","arguments":"{\"input\":\"console.log(23);\"}"}}]}}],
               "usage":{"prompt_tokens":100,"prompt_tokens_details":{"cached_tokens":25},"completion_tokens":20,"reasoning_tokens":7}}
            """);
        frame["choices"]![0]!["delta"]!["tool_calls"]![0]!["function"]!["name"] = alias;
        var events = converter.Accept(frame.ToJsonString()).Concat(converter.Accept("[DONE]")).ToArray();
        var toolStart = Object(Assert.Single(events, e => e.EventType == "content_block_start").Data)["content_block"]!;
        Assert.Equal("functions", toolStart["bridge_tool_namespace"]!.GetValue<string>());
        Assert.True(toolStart["bridge_input_is_grammar_text"]!.GetValue<bool>());
        Assert.Equal("console.log(23);", Object(Assert.Single(events, e => e.EventType == "content_block_delta").Data)
            ["delta"]!["partial_json"]!.GetValue<string>());
        var usage = Object(Assert.Single(events, e => e.EventType == "message_delta").Data)["usage"]!;
        Assert.Equal(100, usage["input_tokens"]!.GetValue<long>());
        Assert.Equal(25, usage["cache_read_input_tokens"]!.GetValue<long>());
        Assert.Equal(7, usage["reasoning_output_tokens"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("function", true)]
    [InlineData("function", false)]
    [InlineData("custom", true)]
    [InlineData("custom", false)]
    public async Task Codex_rejects_ambiguous_tool_history(string kind, bool collisionWithActiveTool)
    {
        var input = new JsonArray();
        var request = new JsonObject { ["model"] = "gemini-4-neon", ["input"] = input };
        if (collisionWithActiveTool)
        {
            request["tools"] = new JsonArray(Object("""
                {"type":"function","name":"old__read","parameters":{"type":"object"}}
                """));
        }
        else
        {
            input.Add(Object("""
                {"type":"function_call","call_id":"first","name":"old__read","arguments":"{}"}
                """));
            input.Add(Object("""
                {"type":"function_call_output","call_id":"first","output":"first result"}
                """));
        }

        if (kind == "function")
        {
            input.Add(Object("""
                {"type":"function_call","call_id":"second","namespace":"old","name":"read","arguments":"{}"}
                """));
            input.Add(Object("""
                {"type":"function_call_output","call_id":"second","output":"second result"}
                """));
        }
        else
        {
            input.Add(Object("""
                {"type":"custom_tool_call","call_id":"second","namespace":"old","name":"read","input":"read a file"}
                """));
            input.Add(Object("""
                {"type":"custom_tool_call_output","call_id":"second","output":"second result"}
                """));
        }

        var ir = await new ResponsesToIrInboundAdapter(NullLogger<ResponsesToIrInboundAdapter>.Instance)
            .AdaptAsync(request.Deserialize(JsonContext.Default.ResponsesRequest)!,
                new Dictionary<string, string>(), CancellationToken.None);

        var failure = Assert.Throws<ChatRequestException>(() => ChatRequestBuilder.Build(ir, codex: true));
        Assert.Contains("tool history", failure.Message);
        Assert.Contains("old__read", failure.Message);
    }

    [Fact]
    public async Task Buffered_Chat_content_and_usage_reach_both_client_edges()
    {
        var upstream = Object("""
            {"id":"turn","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Exact text"}}],
             "usage":{"prompt_tokens":126,"prompt_tokens_details":{"cached_tokens":25},"completion_tokens":20,"reasoning_tokens":7}}
            """);
        var catalog = ChatToolCatalog.Build(new MessagesRequest { Model = "gemini-4-neon", Messages = [] }, default, false);
        var claudeIr = new ChatResponse("gemini-4-neon", catalog, codex: false).ConvertBuffered(upstream);
        var codexIr = new ChatResponse("gemini-4-neon", catalog, codex: true).ConvertBuffered(upstream);
        var claudeAdapter = new ClaudeCodeOutboundAdapter(NullLogger<ClaudeCodeOutboundAdapter>.Instance);
        var claude = Object(Encoding.UTF8.GetString(await claudeAdapter.AdaptBufferedAsync(
            Encoding.UTF8.GetBytes(claudeIr.ToJsonString()), CancellationToken.None)));
        var codex = Object(Encoding.UTF8.GetString(BufferedAnthropicToResponses.TryTranslate(
            Encoding.UTF8.GetBytes(codexIr.ToJsonString()))!));

        Assert.Equal("Exact text", claude["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("Exact text", codex["output"]![0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(101, claude["usage"]!["input_tokens"]!.GetValue<long>());
        Assert.Equal(25, claude["usage"]!["cache_read_input_tokens"]!.GetValue<long>());
        Assert.Equal(126, codex["usage"]!["input_tokens"]!.GetValue<long>());
        Assert.Equal(7, codex["usage"]!["output_tokens_details"]!["reasoning_tokens"]!.GetValue<long>());
    }

    [Fact]
    public void Indexed_Chat_calls_order_interleaved_text_and_usage_until_the_terminal_marker()
    {
        var request = new MessagesRequest
        {
            Model = "gemini-4-neon",
            Messages = [],
            Tools = [new Tool { Name = "read" }, new Tool { Name = "write" }],
        };
        var catalog = ChatToolCatalog.Build(request, default, false);
        var translator = new ChatResponse(request.Model, catalog, codex: false);
        var chunks = new[]
        {
            """{"id":"turn","choices":[{"index":0,"delta":{"content":"Before."}}],"usage":{"prompt_tokens":10,"completion_tokens":1}}""",
            """{"id":"turn","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"read","arguments":"{\"path\":"}}]}}]}""",
            """{"id":"turn","choices":[{"index":0,"delta":{"content":"Between."}}]}""",
            """{"id":"turn","choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"call_b","function":{"name":"write","arguments":"{}"}},{"index":0,"function":{"arguments":"\"A\"}"}}]},"finish_reason":"tool_calls"}]}""",
            """{"id":"turn","choices":[],"usage":{"prompt_tokens":20,"completion_tokens":3}}""",
        };
        var intermediate = chunks.SelectMany(translator.Accept).ToArray();
        Assert.DoesNotContain(intermediate, frame => frame.EventType == "message_stop");
        Assert.False(translator.Completed);
        var events = intermediate.Concat(translator.Accept("[DONE]")).ToArray();
        var blocks = events.Where(frame => frame.EventType == "content_block_start")
            .Select(frame => Object(frame.Data)["content_block"]!).ToArray();
        Assert.Equal(new[] { "text", "tool_use", "text", "tool_use" },
            blocks.Select(block => block["type"]!.GetValue<string>()));
        Assert.Equal("call_a", blocks[1]["id"]!.GetValue<string>());
        Assert.Equal("call_b", blocks[3]["id"]!.GetValue<string>());
        var usage = Object(Assert.Single(events, frame => frame.EventType == "message_delta").Data)["usage"]!;
        Assert.Equal(20, usage["input_tokens"]!.GetValue<long>());
        Assert.Equal(3, usage["output_tokens"]!.GetValue<long>());
        Assert.True(translator.Completed);
        Assert.Throws<UpstreamResponseFailedException>(() =>
            new ChatResponse(request.Model, catalog, false).Accept("[DONE]").ToArray());
    }

    private static JsonObject Object(string json) => JsonNode.Parse(json)!.AsObject();

    private static BridgeContext<MessagesRequest> RouteContext(string model, string effort) => new()
    {
        Request = new BridgeRequest<MessagesRequest>
        {
            Method = "POST", Path = "/cc/v1/messages",
            Body = new MessagesRequest
            {
                Model = model,
                Messages = [],
                OutputConfig = new OutputConfig { Effort = effort },
            },
        },
        Response = new BridgeResponse(),
    };
}
