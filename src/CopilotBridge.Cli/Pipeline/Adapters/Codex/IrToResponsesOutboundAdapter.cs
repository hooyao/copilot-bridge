using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Pipeline.Strategies;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;
using Microsoft.Extensions.Logging;

namespace CopilotBridge.Cli.Pipeline.Adapters.Codex;

/// <summary>
/// T4 — the Codex client-edge OUTBOUND translator: IR Anthropic stream/body →
/// Responses stream/body, back to Codex. The mirror of T3. Stateful for
/// streaming: the IR Anthropic event grammar
/// (<c>message_start</c> → <c>content_block_start/_delta/_stop</c> →
/// <c>message_delta</c> → <c>message_stop</c>) is translated back into the
/// Responses grammar Codex's parser consumes
/// (<c>response.created</c> → <c>output_item.added</c> →
/// <c>output_text.delta</c> / <c>function_call_arguments.delta</c> →
/// <c>output_item.done</c> → <c>response.completed</c>), with NO <c>[DONE]</c>
/// (Codex's parser requires terminal <c>response.completed</c>, §2.5/§3.3).
/// </summary>
internal sealed class IrToResponsesOutboundAdapter : IClientOutboundAdapter<MessagesRequest>
{
    private readonly BridgeContext<MessagesRequest> _ctx;
    private readonly ILogger<IrToResponsesOutboundAdapter> _log;

    public IrToResponsesOutboundAdapter(
        BridgeContext<MessagesRequest> ctx,
        ILogger<IrToResponsesOutboundAdapter> log)
    {
        _ctx = ctx;
        _log = log;
    }

    public string Name => "IrToResponsesOutbound(T4)";

    public async IAsyncEnumerable<SseItem<string>> AdaptStreamAsync(
        IAsyncEnumerable<SseItem<string>> irStream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        _log.LogDebug("adapter {Name}: streaming IR→Responses", Name);
        // C2 — Codex's parser REQUIRES a terminal (response.completed/failed). The
        // happy-path Flush below only runs if the await-foreach completes; if the
        // upstream IR stream throws mid-relay (transient disconnect / premature
        // EOF, common on long streams), a plain `await foreach` would skip Flush
        // and hand Codex a headless stream that hangs. So iterate manually,
        // capture any fault, ALWAYS flush a terminal (response.failed on fault,
        // response.completed otherwise), then rethrow it for endpoint accounting.
        var ledger = _ctx.Response.NativeResponsesEvents;
        var sm = new AnthropicToResponsesStream(_ctx.Request.Body.Model, _log, ledger);
        await using var e = irStream.GetAsyncEnumerator(ct);
        Exception? fault = null;
        try
        {
            while (true)
            {
                bool moved;
                try { moved = await e.MoveNextAsync(); }
                catch (Exception ex) { fault = ex; break; }
                if (!moved) break;
                foreach (var outEvt in sm.Translate(e.Current))
                    yield return outEvt;
            }

            var downstreamCancelled = fault is OperationCanceledException
                && ct.IsCancellationRequested;
            if (!downstreamCancelled)
            {
                var upstreamFailure = fault as UpstreamResponseFailedException;
                // Pi's turn retry classifier recognizes upstream_stream_read_error.
                // Keep the failed terminal so the client discards this attempt before
                // dispatching any tool calls, then let its own retry budget take over.
                var interrupted = upstreamFailure?.Code == UpstreamResponseFailedException.IncompleteStreamCode
                    || fault is UpstreamTimeoutException { Phase: UpstreamTimeoutPhase.StreamIdle }
                    || fault is IOException
                    || (fault is not null && TransientUpstreamError.Is(fault));
                foreach (var tail in sm.FlushTerminal(
                             failed: fault is not null,
                             failureCode: interrupted ? "upstream_stream_read_error" : upstreamFailure?.Code,
                             failureMessage: interrupted
                                 ? "The upstream response stream was interrupted before completion."
                                 : upstreamFailure?.ClientMessage))
                    yield return tail;
            }
        }
        finally
        {
            ledger?.Clear();
        }

        if (fault is not null)
        {
            _log.LogDebug("adapter {Name}: upstream IR stream faulted mid-relay ({Type}: {Message}); "
                + "emitted a terminal response.failed before propagating",
                Name, fault.GetType().Name, fault.Message);
            // Cancellation is expected on client disconnect — don't wrap it.
            if (fault is OperationCanceledException) throw fault;
            // A transient upstream fault is handled by the endpoint's transient
            // branch; rethrow so it's classified there. Non-transient too — the
            // terminal is already on the wire, the endpoint records the error.
            throw fault;
        }
    }

    public ValueTask<byte[]> AdaptBufferedAsync(
        byte[] irBody,
        CancellationToken ct)
    {
        // Whole-response detector delivery can convert a streaming response into
        // a real buffered HTTP error before this adapter's streaming enumerator is
        // ever created. Release any native-event references that T3 accumulated.
        _ctx.Response.NativeResponsesEvents?.Clear();
        var nativeBody = _ctx.Response.BufferedResponsesWireBody;
        if (nativeBody is not null && _ctx.Response.InitialBufferedIrBody is { } initialIr)
            nativeBody = ReferenceEquals(irBody, initialIr)
                ? nativeBody
                : PreserveModelOnlyRewrite(initialIr, irBody, nativeBody);
        else nativeBody = null;
        if (nativeBody is { } original)
        {
            // The native shortcut preserves upstream fields (a model-only rewrite
            // above has already patched that one field). A buffered response
            // can carry reasoning/encrypted_content and fields the IR does not model).
            // The one exception: a custom_tool_call whose id is not `ctc`-prefixed would,
            // passed through unchanged, be echoed next turn and 400 ("Expected an ID
            // that begins with 'ctc'"). So rewrite only that id in place, preserving
            // every other item/property/unknown field with full VALUE fidelity (that
            // rewrite branch re-serializes, so insignificant whitespace/escaping in
            // untouched fields may be normalized — semantic, not byte-for-byte; Codex
            // re-parses the JSON regardless). The far more common no-custom-tool /
            // already-`ctc` case returns the exact original bytes, byte-for-byte.
            var patched = RewriteNonCtcCustomToolCallIds(original);
            _log.LogDebug("adapter {Name}: buffered Responses byte-preserving passthrough bytes={Bytes}{Note}",
                Name, patched.Length, ReferenceEquals(patched, original) ? "" : " (custom_tool_call id rewritten to ctc)");
            return ValueTask.FromResult(patched);
        }

        var translated = BufferedAnthropicToResponses.TryTranslate(irBody);
        if (translated is not null)
        {
            _log.LogDebug("adapter {Name}: buffered IR→Responses in_bytes={InBytes} out_bytes={OutBytes}",
                Name, irBody.Length, translated.Length);
            return ValueTask.FromResult(translated);
        }

        // Upstream non-success envelopes and detector-generated error bodies do
        // not represent successful response IR; preserve their existing surface.
        _log.LogDebug("adapter {Name}: buffered non-message passthrough bytes={Bytes}", Name, irBody.Length);
        return ValueTask.FromResult(irBody);
    }

    private static byte[]? PreserveModelOnlyRewrite(byte[] initialIr, byte[] currentIr, byte[] nativeBody)
    {
        // A model-only detector rewrite must retain native dispatch metadata,
        // replay-valid item ids, reasoning and future fields. Semantic changes
        // still go through T4 reconstruction; never bypass a detector edit.
        try
        {
            if (JsonNode.Parse(initialIr) is not JsonObject initial
                || JsonNode.Parse(currentIr) is not JsonObject current
                || current["model"] is not JsonValue model
                || !model.TryGetValue<string>(out var name)
                || !initial.ContainsKey("model")) return null;
            initial["model"] = name;
            if (!JsonNode.DeepEquals(initial, current)
                || JsonNode.Parse(nativeBody) is not JsonObject native) return null;
            native["model"] = name;
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer)) native.WriteTo(writer);
            return buffer.ToArray();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Return <paramref name="original"/> unchanged unless it carries a
    /// <c>custom_tool_call</c> output item whose <c>id</c> is not <c>ctc</c>-prefixed;
    /// in that case return a copy with those ids rewritten to a deterministic
    /// <c>ctc_</c> id (synthesized from the item's <c>call_id</c>). Every other item,
    /// property, and unknown field is preserved with full VALUE fidelity —
    /// reasoning/encrypted_content blobs and unmodeled fields survive intact, so no
    /// data is lost. Fidelity is semantic, not byte-for-byte: the rewrite branch
    /// re-serializes via <see cref="Utf8JsonWriter"/>, which may normalize insignificant
    /// JSON whitespace/escaping in untouched fields. That is acceptable — this branch
    /// only fires on the rare corrective path where the upstream itself sent a
    /// non-conforming id (which would otherwise 400 the echo turn), Codex re-parses the
    /// JSON regardless, and the common (no custom tool call, or already-<c>ctc</c>) case
    /// still returns the exact original bytes byte-for-byte (the cheap substring
    /// pre-filter and the no-rewrite-needed early return both short-circuit to
    /// <paramref name="original"/>).
    /// </summary>
    private static byte[] RewriteNonCtcCustomToolCallIds(byte[] original)
    {
        if (original.AsSpan().IndexOf("custom_tool_call"u8) < 0)
            return original;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(original); }
        catch (JsonException) { return original; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("output", out var output)
                || output.ValueKind != JsonValueKind.Array)
                return original;

            // First pass: is any rewrite actually needed? If not, return the exact
            // original bytes (byte-identical passthrough contract holds).
            var needsRewrite = false;
            foreach (var item in output.EnumerateArray())
            {
                if (IsNonCtcCustomToolCall(item)) { needsRewrite = true; break; }
            }
            if (!needsRewrite) return original;

            using var buffer = new MemoryStream(original.Length + 64);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                foreach (var prop in root.EnumerateObject())
                {
                    if (!prop.NameEquals("output"))
                    {
                        prop.WriteTo(w);   // verbatim: id/model/usage/status/unknowns
                        continue;
                    }
                    w.WritePropertyName("output");
                    w.WriteStartArray();
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (!IsNonCtcCustomToolCall(item))
                        {
                            item.WriteTo(w);   // verbatim: reasoning, messages, ctc-ok tools
                            continue;
                        }
                        // Copy the offending custom_tool_call, replacing ONLY its id.
                        var callId = item.TryGetProperty("call_id", out var cid) && cid.ValueKind == JsonValueKind.String
                            ? cid.GetString() ?? "" : "";
                        w.WriteStartObject();
                        foreach (var f in item.EnumerateObject())
                        {
                            if (f.NameEquals("id"))
                                w.WriteString("id", SynthesizeCtcId(callId));
                            else
                                f.WriteTo(w);
                        }
                        // If the item had no id property at all, add a conforming one.
                        if (!item.TryGetProperty("id", out _))
                            w.WriteString("id", SynthesizeCtcId(callId));
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            return buffer.ToArray();
        }
    }

    private static bool IsNonCtcCustomToolCall(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("type", out var t)
            || t.ValueKind != JsonValueKind.String
            || t.GetString() != "custom_tool_call")
            return false;
        var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString() : null;
        return id is null || !id.StartsWith("ctc", StringComparison.Ordinal);
    }

    /// <summary>
    /// Deterministically synthesize a <c>ctc_</c>-prefixed id from a call_id (unique per
    /// call → stable, collision-free, no RNG). Mirrors the streaming T4 fallback; Copilot
    /// only checks the <c>ctc</c> prefix on the echoed id, not the exact value.
    /// </summary>
    private static string SynthesizeCtcId(string callId)
    {
        var suffix = callId.StartsWith("call_", StringComparison.Ordinal)
            ? callId["call_".Length..]
            : callId;
        return suffix.Length > 0 ? "ctc_" + suffix : "ctc_bridge";
    }
}

/// <summary>
/// State machine for T4 streaming: IR Anthropic events → Responses events.
/// Reassembles the content-block structure and emits Responses-shaped SSE. Tool
/// argument fragments (<c>input_json_delta</c>) become
/// <c>response.function_call_arguments.delta</c>; text deltas become
/// <c>response.output_text.delta</c>; the terminal becomes
/// <c>response.completed</c>.
/// </summary>
internal sealed class AnthropicToResponsesStream
{
    private const string FailedStopReason = "error";
    private readonly string _model;
    private readonly ILogger? _log;
    private readonly NativeResponsesEventLedger? _nativeLedger;
    private int _seq;
    private bool _created;
    private int _outputIndex = -1;
    private string? _currentBlockType; // "text" | "tool_use"
    private string _itemId = "";
    private string _toolCallId = "";
    private string _toolName = "";
    // The tool's non-default namespace (gpt-5.6 collaboration/MCP), lifted off the
    // tool_use content_block's bridge-internal marker (bridge_tool_namespace) that
    // T3 stamped from Copilot's function_call item. Re-emitted on the Codex-facing
    // function_call output item so Codex can round-trip it next turn. "" for a plain
    // default-namespace tool → the namespace field is omitted (byte-identical).
    private string _toolNamespace = "";
    // True when the current tool_use block is a CUSTOM (grammar) tool — carried on
    // T3's bridge_input_is_grammar_text marker. gpt-5.6's `exec` is a custom tool, and
    // codex 0.144.1's exec handler ONLY accepts ToolPayload::Custom{input} (a
    // custom_tool_call item + custom_tool_call_input.* events). Emitting it as a
    // function_call (arguments) makes codex construct ToolPayload::Function and fatal
    // with "tool exec invoked with incompatible payload" — every exec aborts at
    // dispatch. So a marked block must re-emit the native custom_tool_call shape, NOT
    // function_call. Reset per block in OnBlockStart/OnBlockStop.
    private bool _toolIsCustom;
    // The REAL upstream custom_tool_call id (a `ctc_`-prefixed Responses item id)
    // that T3 captured and rode out on the content_block_stop marker
    // bridge_custom_tool_call_id. Stamped on the COMPLETED custom_tool_call item
    // (output_item.done + response.completed output[]) — the id Codex stores and
    // echoes next turn, which Copilot REQUIRES to begin with `ctc`. Empty when T3
    // never observed one (older upstream / non-streaming edge); T4 then keeps the
    // deterministic `ctc_`-synthesized _itemId, still prefix-conformant. Set at
    // block-stop, reset per block.
    private string _customToolCallId = "";
    // True while the current block is a web_search_call carrier — a text block T3
    // stamped with bridge_web_search_call. Such a block re-emits the Copilot
    // server-tool lifecycle (output_item.added + web_search_call.in_progress/
    // .searching/.completed + output_item.done) so codex sees the search it ran,
    // instead of an empty text message. Reset per block.
    private bool _blockIsWebSearch;
    // True while the current block is a reasoning carrier — a redacted_thinking block
    // T3 pushed into the IR for whichever client edge needs it. The native Codex edge
    // restores reasoning from the event ledger instead, so such a block produces no
    // Codex-facing output item at all. Reset per block.
    private bool _blockIsReasoning;
    // The full web_search_call item JSON T3 carried on the block-start marker
    // (bridge_web_search_call, status:in_progress at open) and later the completed
    // item on the block-stop marker (bridge_web_search_call_result, with `action`).
    // Re-emitted verbatim as the Codex-facing output item. Reset per block.
    private string _webSearchItemAdded = "";
    private string _argsBuffer = "";
    private string _textBuffer = "";
    private string _stopReason = "end_turn";
    private long _inputTokens;
    private long _outputTokens;
    // Cache + reasoning sub-counts T3 carried off Copilot's terminal (cached
    // SUBSET of _inputTokens, reasoning SUBSET of _outputTokens). Restored into
    // the Responses usage *_details so Codex's prompt-cache telemetry is honest.
    private long _cachedInputTokens;
    private long _reasoningOutputTokens;
    // Accumulated completed output items, for a synthesized terminal `output[]`.
    // Keep the native output index separately: hidden reasoning carriers are omitted
    // from this list, so list position is not necessarily the source output_index.
    private readonly List<CompletedOutputItem> _completedItems = [];
    private int? _nativeOutputIndexForOpenBlock;
    private bool _nativeMode;
    private bool _nativeTerminalDelivered;
    private bool _nativeMutationFailed;
    private int _nativeExpectedOrdinal;
    private string? _nativeModelOverride;
    private string _failureCode = "upstream_error";
    private string _failureMessage = UpstreamResponseFailedException.GenericClientMessage;
    private readonly List<SseItem<string>> _nativeActualSemantic = [];
    private readonly Dictionary<int, NativeCustomToolCall> _nativeCustomToolsByOutput = [];
    private readonly Dictionary<string, NativeCustomToolCall> _nativeCustomToolsByCallId =
        new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _nativeMessageIdsByOutput = [];
    private string _nativeResponseId = "";

    public AnthropicToResponsesStream(
        string model,
        ILogger? log = null,
        NativeResponsesEventLedger? nativeLedger = null)
    {
        _model = model;
        _log = log;
        _nativeLedger = nativeLedger;
    }

    public IEnumerable<SseItem<string>> Translate(SseItem<string> irEvt)
    {
        // A downstream keepalive is bridge activity, not an upstream Responses event.
        // Pass it through before native-mode semantic accumulation so it resets
        // Codex's parsed-event idle watchdog without consuming a ledger ordinal or
        // making the next genuine fidelity group look mutated. Reference identity is
        // deliberate: an upstream event with identical JSON still belongs to T3/T4.
        if (StreamKeepAlive.IsInjected(irEvt))
        {
            yield return irEvt;
            yield break;
        }

        if (irEvt.EventType == NativeResponsesEventCarrier.BeginType)
        {
            _nativeMode = true;
            _nativeTerminalDelivered = false;
            _nativeMutationFailed = false;
            _nativeExpectedOrdinal = 0;
            _nativeActualSemantic.Clear();
            yield break;
        }

        if (irEvt.EventType == NativeResponsesEventCarrier.EventType)
        {
            if (!_nativeMode
                || !NativeResponsesEventCarrier.TryRead(
                    irEvt, _nativeLedger, out var ordinal, out var original, out var expectedSemantic))
            {
                _log?.LogWarning("T4: malformed or out-of-context native Responses carrier; failing closed");
                _nativeMutationFailed = true;
                _stopReason = FailedStopReason;
                yield break;
            }

            var unchanged = !_nativeMutationFailed
                && ordinal == _nativeExpectedOrdinal
                && SemanticSequenceEquals(_nativeActualSemantic, expectedSemantic);
            if (!unchanged
                && ordinal == _nativeExpectedOrdinal
                && TryAcceptModelOnlyRewrite(expectedSemantic, _nativeActualSemantic, out var rewrittenModel))
            {
                _nativeModelOverride = rewrittenModel;
                unchanged = true;
            }

            if (unchanged)
            {
                var restored = RewriteNativeProtocolIds(original);
                restored = ApplyNativeModelOverride(restored, _nativeModelOverride);
                yield return restored;
                if (IsResponsesTerminal(restored))
                    _nativeTerminalDelivered = true;
            }
            else
            {
                // The original semantic group was dropped or rewritten in a way
                // other than the one proven model-only rewrite. Do not try to
                // reconstruct a partial replacement from state already accumulated
                // by the streaming grammar machine: that could reintroduce content
                // a detector intentionally removed. Fail closed through the native
                // terminal; current production detectors use Abort for content
                // rejection and the exact model-only path above for rewriting.
                _log?.LogWarning(
                    "T4: native Responses source event {Ordinal} was changed by response inspection; failing closed",
                    ordinal);
                _nativeMutationFailed = true;
                _stopReason = FailedStopReason;
            }

            _nativeExpectedOrdinal = ordinal + 1;
            _nativeActualSemantic.Clear();
            yield break;
        }

        if (_nativeMode)
        {
            _nativeActualSemantic.Add(irEvt);
            foreach (var _ in TranslateSemantic(irEvt)) { }
            yield break;
        }

        foreach (var generated in TranslateSemantic(irEvt))
            yield return generated;
    }

    private IEnumerable<SseItem<string>> TranslateSemantic(SseItem<string> irEvt)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(irEvt.Data); }
        catch (JsonException ex)
        {
            if (!string.IsNullOrWhiteSpace(irEvt.Data))
                _log?.LogWarning("T4: dropped unparseable IR stream event (type={EventType}): {Error}",
                    irEvt.EventType, ex.Message);
            yield break;
        }
        using (doc)
        {
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : irEvt.EventType;

            switch (type)
            {
                case "error":
                    // A response detector aborted the semantic IR stream. There is
                    // deliberately no native carrier after the aborting event, so
                    // latch a failed terminal here. Flush must NOT close an open
                    // tool/text block as a successful output item first.
                    _stopReason = FailedStopReason;
                    break;

                case "message_start":
                    if (!_created)
                    {
                        _created = true;
                        yield return Ev("response.created", ResponseEnvelope("response.created", "in_progress"));
                        yield return Ev("response.in_progress", ResponseEnvelope("response.in_progress", "in_progress"));
                    }
                    break;

                case "content_block_start":
                    foreach (var s in OnBlockStart(root)) yield return s;
                    break;

                case "content_block_delta":
                    foreach (var s in OnBlockDelta(root)) yield return s;
                    break;

                case "content_block_stop":
                    foreach (var s in OnBlockStop(root)) yield return s;
                    break;

                case "message_delta":
                    // Carry the stop_reason + usage for the terminal status.
                    if (root.TryGetProperty("delta", out var md)
                        && md.TryGetProperty("stop_reason", out var sr)
                        && sr.ValueKind == JsonValueKind.String)
                        _stopReason = sr.GetString()!;
                    if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        if (u.TryGetProperty("input_tokens", out var it) && it.TryGetInt64(out var i)) _inputTokens = i;
                        if (u.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt64(out var o)) _outputTokens = o;
                        // T3 stashes Copilot's real cache/reasoning sub-counts here; restore
                        // them on the terminal (UsageJson) instead of emitting zeros, else
                        // Codex shows 0% cache even on a near-total prompt-cache hit.
                        if (u.TryGetProperty("cache_read_input_tokens", out var cr) && cr.TryGetInt64(out var c)) _cachedInputTokens = c;
                        if (u.TryGetProperty("reasoning_output_tokens", out var rr) && rr.TryGetInt64(out var r)) _reasoningOutputTokens = r;
                    }
                    break;

                case "message_stop":
                    // handled in Flush (terminal)
                    break;
            }
        }
    }

    public IEnumerable<SseItem<string>> Flush()
    {
        if (_nativeTerminalDelivered) yield break;
        if (!_created) yield break;
        if (IsFailed())
        {
            // A fault/abort is not a successful block boundary. Discard the
            // partially assembled block and emit only the honest failed terminal;
            // synthesizing arguments.done/output_item.done here makes Codex commit
            // a tool call the upstream never completed.
            ResetOpenBlock();
            yield return Ev("response.failed", FailedEnvelope());
            _created = false;
            yield break;
        }
        foreach (var s in OnBlockStop()) yield return s;
        var reason = ResponsesTerminalReason.FromStopReason(_stopReason);
        var eventType = reason is null ? "response.completed" : "response.incomplete";
        yield return Ev(eventType, TerminalEnvelope(eventType, reason));
        _created = false;
    }

    private void ResetOpenBlock()
    {
        _currentBlockType = null;
        _argsBuffer = "";
        _textBuffer = "";
        _toolNamespace = "";
        _toolIsCustom = false;
        _customToolCallId = "";
        _blockIsWebSearch = false;
        _blockIsReasoning = false;
        _webSearchItemAdded = "";
        _nativeOutputIndexForOpenBlock = null;
    }

    /// <summary>
    /// Guarantee a terminal even when the IR stream ended/threw without a
    /// message_stop (C2). <paramref name="failed"/> forces response.failed. If no
    /// message_start was seen (empty stream), synthesize the opening envelopes so
    /// the terminal is well-formed and Codex's parser always sees a complete turn.
    /// </summary>
    public IEnumerable<SseItem<string>> FlushTerminal(
        bool failed,
        string? failureCode = null,
        string? failureMessage = null)
    {
        if (_nativeTerminalDelivered) yield break;
        if (failed && _stopReason != FailedStopReason)
            _stopReason = FailedStopReason;
        if (failed && !string.IsNullOrEmpty(failureCode))
            _failureCode = failureCode;
        if (failed && failureMessage is not null)
            _failureMessage = failureMessage;
        if (!_created)
        {
            _created = true;
            yield return RewriteNativeProtocolIds(
                Ev("response.created", ResponseEnvelope("response.created", "in_progress")));
            yield return RewriteNativeProtocolIds(
                Ev("response.in_progress", ResponseEnvelope("response.in_progress", "in_progress")));
        }
        // A native response.failed throws in T3 before its carrier is recorded, so
        // Flush must synthesize the terminal from semantic state. Route that generated
        // terminal through the same identity correction as restored native terminals;
        // otherwise a message already sent with its output_item.added id reappears in
        // response.failed.output as generated item_N and Codex creates a duplicate item.
        foreach (var s in Flush()) yield return RewriteNativeProtocolIds(s);
    }

    private static bool SemanticSequenceEquals(
        IReadOnlyList<SseItem<string>> actual,
        in NativeSemanticSequence expected)
    {
        if (actual.Count != expected.Count) return false;
        for (var i = 0; i < actual.Count; i++)
        {
            var expectedItem = expected.At(i);
            if (!string.Equals(actual[i].EventType, expectedItem.EventType, StringComparison.Ordinal)
                || !string.Equals(actual[i].Data, expectedItem.Data, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool TryAcceptModelOnlyRewrite(
        in NativeSemanticSequence expected,
        IReadOnlyList<SseItem<string>> actual,
        out string rewrittenModel)
    {
        rewrittenModel = "";
        if (expected.Count != actual.Count) return false;
        var rewrites = 0;
        for (var i = 0; i < expected.Count; i++)
        {
            var expectedItem = expected.At(i);
            if (!string.Equals(expectedItem.EventType, actual[i].EventType, StringComparison.Ordinal))
                return false;
            if (string.Equals(expectedItem.Data, actual[i].Data, StringComparison.Ordinal))
                continue;
            if (expectedItem.EventType != "message_start") return false;

            try
            {
                var expectedNode = JsonNode.Parse(expectedItem.Data) as JsonObject;
                var actualNode = JsonNode.Parse(actual[i].Data) as JsonObject;
                var expectedMessage = expectedNode?["message"] as JsonObject;
                var actualMessage = actualNode?["message"] as JsonObject;
                if (expectedMessage is null || actualMessage is null
                    || actualMessage["model"]?.GetValue<string>() is not { Length: > 0 } model)
                    return false;
                expectedMessage["model"] = model;
                if (!JsonNode.DeepEquals(expectedNode, actualNode)) return false;
                rewrittenModel = model;
                rewrites++;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return false;
            }
        }
        return rewrites == 1;
    }

    private static SseItem<string> ApplyNativeModelOverride(
        in SseItem<string> original,
        string? model)
    {
        if (string.IsNullOrEmpty(model)) return original;
        try
        {
            if (JsonNode.Parse(original.Data) is not JsonObject root
                || root["response"] is not JsonObject response
                || !response.ContainsKey("model"))
                return original;
            response["model"] = model;
            return new SseItem<string>(root.ToJsonString(), original.EventType);
        }
        catch (JsonException)
        {
            return original;
        }
    }

    /// <summary>
    /// Apply the two declared identity corrections while restoring native Responses
    /// events. Custom tools need an echo-safe ctc id. Messages need one stable id
    /// across their lifecycle because Codex merges the streamed and completed item by
    /// id, while Copilot may emit a different opaque value on every event.
    /// </summary>
    private SseItem<string> RewriteNativeProtocolIds(in SseItem<string> original)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(original.Data) as JsonObject; }
        catch (JsonException) { return original; }
        if (root is null || root["type"]?.GetValue<string>() is not { } type)
            return original;

        var changed = false;
        if (type == "response.created"
            && root["response"]?["id"]?.GetValue<string>() is { Length: > 0 } responseId)
            _nativeResponseId = responseId;

        if (type == "response.output_item.added"
            && root["output_index"]?.GetValue<int>() is { } addedIndex
            && root["item"] is JsonObject added)
        {
            // The semantic content_block_start is consumed immediately before its
            // native carrier. Bind that open generated block to the authoritative
            // Responses output_index so a later synthesized terminal does not infer
            // provenance from its compacted output[] position.
            if (_currentBlockType is not null && !_blockIsReasoning)
                _nativeOutputIndexForOpenBlock = addedIndex;

            if (added["type"]?.GetValue<string>() == "custom_tool_call"
                && added["call_id"]?.GetValue<string>() is { Length: > 0 } callId)
            {
                var state = new NativeCustomToolCall(callId, SynthesizeCtcId(callId));
                _nativeCustomToolsByOutput[addedIndex] = state;
                _nativeCustomToolsByCallId[callId] = state;
                changed |= SetStringIfDifferent(added, "id", state.SynthesizedId);
            }
            else if (added["type"]?.GetValue<string>() == "message")
            {
                var canonicalId = added["id"]?.GetValue<string>() is { Length: > 0 } addedId
                    ? addedId
                    : SynthesizeMessageId(_nativeResponseId, addedIndex, original.Data);
                _nativeMessageIdsByOutput[addedIndex] = canonicalId;
                changed |= SetStringIfDifferent(added, "id", canonicalId);
            }
        }

        if (type is "response.custom_tool_call_input.delta" or "response.custom_tool_call_input.done"
            && root["output_index"]?.GetValue<int>() is { } inputIndex
            && _nativeCustomToolsByOutput.TryGetValue(inputIndex, out var inputState))
        {
            if (root["item_id"]?.GetValue<string>() is { Length: > 0 } observed
                && observed.StartsWith("ctc", StringComparison.Ordinal))
                inputState.StableId = observed;
            changed |= SetStringIfDifferent(
                root, "item_id", inputState.StableId ?? inputState.SynthesizedId);
        }

        if (type == "response.output_item.done"
            && root["output_index"]?.GetValue<int>() is { } doneIndex
            && root["item"] is JsonObject done)
        {
            if (done["type"]?.GetValue<string>() == "custom_tool_call"
                && _nativeCustomToolsByOutput.TryGetValue(doneIndex, out var doneState))
                changed |= SetStringIfDifferent(
                    done, "id", doneState.StableId ?? doneState.SynthesizedId);
            else if (done["type"]?.GetValue<string>() == "message"
                     && _nativeMessageIdsByOutput.TryGetValue(doneIndex, out var messageId))
                changed |= SetStringIfDifferent(done, "id", messageId);
        }

        if (root["output_index"]?.GetValue<int>() is { } eventOutputIndex
            && _nativeMessageIdsByOutput.TryGetValue(eventOutputIndex, out var eventMessageId)
            && root.ContainsKey("item_id"))
            changed |= SetStringIfDifferent(root, "item_id", eventMessageId);

        if (type is "response.completed" or "response.incomplete" or "response.failed"
            && root["response"]?["output"] is JsonArray output)
        {
            for (var outputIndex = 0; outputIndex < output.Count; outputIndex++)
            {
                var node = output[outputIndex];
                if (node is not JsonObject item
                    || item["type"]?.GetValue<string>() is not { } itemType)
                    continue;
                if (itemType == "custom_tool_call"
                    && item["call_id"]?.GetValue<string>() is { } terminalCallId
                    && _nativeCustomToolsByCallId.TryGetValue(terminalCallId, out var terminalState))
                    changed |= SetStringIfDifferent(
                        item, "id", terminalState.StableId ?? terminalState.SynthesizedId);
                else if (itemType == "message"
                         && _nativeMessageIdsByOutput.TryGetValue(
                             NativeOutputIndexForTerminalItem(type, outputIndex),
                             out var terminalMessageId))
                    changed |= SetStringIfDifferent(item, "id", terminalMessageId);
            }
        }

        return changed
            ? new SseItem<string>(root.ToJsonString(), original.EventType)
            : original;
    }

    private int NativeOutputIndexForTerminalItem(string terminalType, int terminalOrdinal)
    {
        if (terminalType == "response.failed"
            && terminalOrdinal < _completedItems.Count
            && _completedItems[terminalOrdinal].NativeOutputIndex is { } nativeOutputIndex)
            return nativeOutputIndex;
        return terminalOrdinal;
    }

    private static bool SetStringIfDifferent(JsonObject owner, string property, string value)
    {
        if (owner[property]?.GetValue<string>() == value)
            return false;
        owner[property] = value;
        return true;
    }

    private static string SynthesizeMessageId(string responseId, int outputIndex, string addedEvent)
    {
        var material = $"{responseId}\u001f{outputIndex}\u001f{addedEvent}";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return "item_" + Convert.ToHexString(digest).ToLowerInvariant();
    }

    private sealed class NativeCustomToolCall(string callId, string synthesizedId)
    {
        internal string CallId { get; } = callId;
        internal string SynthesizedId { get; } = synthesizedId;
        internal string? StableId { get; set; }
    }

    private readonly record struct CompletedOutputItem(string Json, int? NativeOutputIndex);

    private static bool IsResponsesTerminal(in SseItem<string> item) =>
        item.EventType is "response.completed" or "response.incomplete" or "response.failed";

    private IEnumerable<SseItem<string>> OnBlockStart(JsonElement root)
    {
        var cb = root.TryGetProperty("content_block", out var c) ? c : default;
        var blockType = cb.ValueKind == JsonValueKind.Object && cb.TryGetProperty("type", out var bt)
            ? bt.GetString() : "text";
        _outputIndex++;
        _currentBlockType = blockType;
        _argsBuffer = "";
        _textBuffer = "";
        _blockIsWebSearch = false;
        _blockIsReasoning = false;
        _webSearchItemAdded = "";
        _nativeOutputIndexForOpenBlock = null;

        // A reasoning carrier: T3 pushed the Responses reasoning item into the IR as a
        // hidden redacted_thinking block so any client edge can pull what it needs. THIS
        // edge does not need it — a native Codex response restores the original reasoning
        // events from the event ledger — so skip the block rather than render it as an
        // (empty) assistant message.
        if (blockType == "redacted_thinking")
        {
            _blockIsReasoning = true;
            _outputIndex--;
            yield break;
        }

        // A web_search_call carrier: T3 opened a text block stamped with
        // bridge_web_search_call (the in-progress item). Re-emit Copilot's server-tool
        // lifecycle to codex — output_item.added(web_search_call) +
        // web_search_call.in_progress — instead of a text message. The item's own id
        // is preserved (codex keys the lifecycle events off it). The completed item
        // (with `action`) rides out on OnBlockStop from bridge_web_search_call_result.
        if (blockType == "text"
            && cb.ValueKind == JsonValueKind.Object
            && cb.TryGetProperty("bridge_web_search_call", out var wsItem)
            && wsItem.ValueKind == JsonValueKind.Object)
        {
            _blockIsWebSearch = true;
            _webSearchItemAdded = wsItem.GetRawText();
            _itemId = wsItem.TryGetProperty("id", out var wid) && wid.ValueKind == JsonValueKind.String
                ? wid.GetString() ?? ("item_" + _outputIndex)
                : "item_" + _outputIndex;
            yield return Ev("response.output_item.added",
                $"{{\"type\":\"response.output_item.added\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item\":{_webSearchItemAdded}}}");
            yield return Ev("response.web_search_call.in_progress",
                $"{{\"type\":\"response.web_search_call.in_progress\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item_id\":{Enc(_itemId)}}}");
            yield break;
        }

        if (blockType == "tool_use")
        {
            _toolCallId = cb.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
            _toolName = cb.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            // Lift the tool namespace off T3's bridge-internal marker (present only
            // for a non-default-namespace gpt-5.6 collaboration/MCP tool) so the
            // Codex-facing function_call carries it — required for the echo round-trip.
            _toolNamespace = cb.TryGetProperty("bridge_tool_namespace", out var ns)
                && ns.ValueKind == JsonValueKind.String
                ? ns.GetString() ?? "" : "";
            // A CUSTOM (grammar) tool — exec — must be re-emitted as a custom_tool_call
            // item (codex 0.144.1's exec handler rejects a function_call as an
            // "incompatible payload"). T3 stamped bridge_input_is_grammar_text on the block.
            _toolIsCustom = cb.TryGetProperty("bridge_input_is_grammar_text", out var gt)
                && gt.ValueKind == JsonValueKind.True;
            // Observability tripwire: `exec` is a custom (grammar) tool and MUST be
            // emitted as a custom_tool_call. If it ever arrives WITHOUT the grammar
            // marker, T4 would emit a function_call → codex fatals "incompatible payload"
            // and aborts every exec — a failure invisible in HTTP status (bridge stays
            // 200). This warning surfaces that mis-shape at the bridge instead of only at
            // the downstream codex abort. (The original exec bug had no such signal.)
            if (!_toolIsCustom && string.Equals(_toolName, "exec", StringComparison.Ordinal))
                _log?.LogWarning(
                    "T4: tool 'exec' arrived WITHOUT the grammar marker — emitting it as a "
                    + "function_call, which codex rejects as an incompatible payload. Upstream "
                    + "may have changed the exec item shape (call_id={CallId}).", _toolCallId);
            // A CUSTOM tool's item id MUST begin with `ctc` — Copilot's /responses
            // 400s otherwise once Codex echoes the item back next turn ("Expected an
            // ID that begins with 'ctc'"). The real upstream ctc_ id only arrives on
            // the content_block_stop marker (T3 captures it late, from the input.*
            // events), so the added item + input deltas use a DETERMINISTIC ctc_
            // synthesis from the call_id; block-stop then overrides _itemId with the
            // real captured id for the completed item. Both are ctc-prefixed, so the
            // echo is accepted whichever id Codex keys off. A plain function/message
            // item is unaffected — it keeps the item_N id (T2 rebuilds it without an
            // id, so it never leaks upstream).
            _itemId = _toolIsCustom ? SynthesizeCtcId(_toolCallId) : "item_" + _outputIndex;
            _customToolCallId = "";
            yield return Ev("response.output_item.added",
                $"{{\"type\":\"response.output_item.added\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item\":{ToolCallItem(status: "in_progress", itemId: _itemId)}}}");
        }
        else
        {
            _itemId = "item_" + _outputIndex;
            yield return Ev("response.output_item.added",
                $"{{\"type\":\"response.output_item.added\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item\":{MessageItem(status: "in_progress", text: null)}}}");
            // Codex expects a content part to be opened before text deltas.
            yield return Ev("response.content_part.added",
                $"{{\"type\":\"response.content_part.added\",\"sequence_number\":{_seq++},\"item_id\":{Enc(_itemId)},\"output_index\":{_outputIndex},\"content_index\":0,\"part\":{{\"type\":\"output_text\",\"text\":\"\",\"annotations\":[]}}}}");
        }
    }

    private IEnumerable<SseItem<string>> OnBlockDelta(JsonElement root)
    {
        if (!root.TryGetProperty("delta", out var delta)) yield break;
        var dtype = delta.TryGetProperty("type", out var dt) ? dt.GetString() : null;
        switch (dtype)
        {
            case "text_delta":
                var text = delta.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                _textBuffer += text;
                yield return Ev("response.output_text.delta",
                    $"{{\"type\":\"response.output_text.delta\",\"sequence_number\":{_seq++},\"item_id\":{Enc(_itemId)},\"output_index\":{_outputIndex},\"content_index\":0,\"delta\":{Enc(text)}}}");
                break;
            case "input_json_delta":
                var pj = delta.TryGetProperty("partial_json", out var p) ? p.GetString() ?? "" : "";
                _argsBuffer += pj;
                // Custom (grammar) tool → stream via custom_tool_call_input.delta (field
                // `delta`); a plain function tool → function_call_arguments.delta. codex
                // routes the input by the event family, so exec MUST use the custom one.
                yield return _toolIsCustom
                    ? Ev("response.custom_tool_call_input.delta",
                        $"{{\"type\":\"response.custom_tool_call_input.delta\",\"sequence_number\":{_seq++},\"item_id\":{Enc(_itemId)},\"output_index\":{_outputIndex},\"delta\":{Enc(pj)}}}")
                    : Ev("response.function_call_arguments.delta",
                        $"{{\"type\":\"response.function_call_arguments.delta\",\"sequence_number\":{_seq++},\"item_id\":{Enc(_itemId)},\"output_index\":{_outputIndex},\"delta\":{Enc(pj)}}}");
                break;
        }
    }

    private IEnumerable<SseItem<string>> OnBlockStop(JsonElement root = default)
    {
        if (_currentBlockType is null) yield break;
        if (_blockIsReasoning)
        {
            // The carrier produced no Codex-facing output item on start, so there is
            // nothing to close here either — the native events come from the ledger.
            ResetOpenBlock();
            yield break;
        }
        if (_blockIsWebSearch)
        {
            // Close the web_search_call lifecycle. The completed item (carrying its
            // `action` — search queries / opened url) rides out on T3's block-stop
            // marker bridge_web_search_call_result. Two cases:
            //  • marker PRESENT (the normal output_item.done path) → emit the full
            //    lifecycle .searching → .completed → output_item.done with the real
            //    completed item.
            //  • marker ABSENT → the search block was closed WITHOUT a completed item
            //    (T3.Flush closing an open block on response.incomplete: an interrupted
            //    search). Do NOT fabricate `.completed` + an output_item.done that
            //    claims status:"completed"/"in_progress" as done — that would tell Codex
            //    a search finished that did not. Emit output_item.done with the item in
            //    its ACTUAL (in-progress) state and NO .completed event. Codex tolerates
            //    a partial web_search_call (its parser degrades a missing/partial action
            //    to `Other`), so an honest interrupted item is safe; a fabricated
            //    completion is not.
            var hasCompleted =
                root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("bridge_web_search_call_result", out var wsDone)
                && wsDone.ValueKind == JsonValueKind.Object;
            if (hasCompleted)
            {
                var completedItem = root.GetProperty("bridge_web_search_call_result").GetRawText();
                yield return Ev("response.web_search_call.searching",
                    $"{{\"type\":\"response.web_search_call.searching\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item_id\":{Enc(_itemId)}}}");
                yield return Ev("response.web_search_call.completed",
                    $"{{\"type\":\"response.web_search_call.completed\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item_id\":{Enc(_itemId)}}}");
                _completedItems.Add(new CompletedOutputItem(
                    completedItem, _nativeOutputIndexForOpenBlock));
                yield return Ev("response.output_item.done",
                    $"{{\"type\":\"response.output_item.done\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item\":{completedItem}}}");
            }
            else if (_webSearchItemAdded.Length > 0)
            {
                // Interrupted search: close the item as-is (in-progress), no .completed.
                _completedItems.Add(new CompletedOutputItem(
                    _webSearchItemAdded, _nativeOutputIndexForOpenBlock));
                yield return Ev("response.output_item.done",
                    $"{{\"type\":\"response.output_item.done\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item\":{_webSearchItemAdded}}}");
            }
            _currentBlockType = null;
            _blockIsWebSearch = false;
            _webSearchItemAdded = "";
            _nativeOutputIndexForOpenBlock = null;
            yield break;
        }
        if (_currentBlockType == "tool_use")
        {
            // Lift the real upstream ctc_ id T3 captured (rode out on the
            // content_block_stop marker). It becomes the COMPLETED item's id — the id
            // Codex echoes next turn, which Copilot requires to begin with `ctc`.
            // Enforce the `ctc` prefix HERE, at the consumption boundary, not just at
            // T3's capture: this adapter's invariant is that it never emits a non-`ctc`
            // custom-tool id, so a malformed/replayed IR event carrying a non-conforming
            // marker (e.g. `item_1`) must NOT override the safe synthesized id and
            // reintroduce the follow-up 400. Non-conforming or absent → keep the
            // deterministic ctc_ synthesis already in _itemId.
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("bridge_custom_tool_call_id", out var ctc)
                && ctc.ValueKind == JsonValueKind.String
                && ctc.GetString() is { Length: > 0 } realId
                && realId.StartsWith("ctc", StringComparison.Ordinal))
                _customToolCallId = realId;
            var completedItemId = _customToolCallId.Length > 0 ? _customToolCallId : _itemId;
            if (_toolIsCustom)
            {
                // Custom (grammar) tool — exec: close with custom_tool_call_input.done
                // (field `input`) + a custom_tool_call output item (codex requires the
                // Custom payload shape, else "incompatible payload").
                yield return Ev("response.custom_tool_call_input.done",
                    $"{{\"type\":\"response.custom_tool_call_input.done\",\"sequence_number\":{_seq++},\"item_id\":{Enc(completedItemId)},\"output_index\":{_outputIndex},\"input\":{Enc(_argsBuffer)}}}");
            }
            else
            {
                yield return Ev("response.function_call_arguments.done",
                    $"{{\"type\":\"response.function_call_arguments.done\",\"sequence_number\":{_seq++},\"item_id\":{Enc(completedItemId)},\"output_index\":{_outputIndex},\"arguments\":{Enc(_argsBuffer)}}}");
            }
            var toolItem = ToolCallItem(status: "completed", itemId: completedItemId);
            _completedItems.Add(new CompletedOutputItem(
                toolItem, _nativeOutputIndexForOpenBlock));
            yield return Ev("response.output_item.done",
                $"{{\"type\":\"response.output_item.done\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item\":{toolItem}}}");
        }
        else
        {
            // Close the text: output_text.done → content_part.done → output_item.done.
            yield return Ev("response.output_text.done",
                $"{{\"type\":\"response.output_text.done\",\"sequence_number\":{_seq++},\"item_id\":{Enc(_itemId)},\"output_index\":{_outputIndex},\"content_index\":0,\"text\":{Enc(_textBuffer)}}}");
            yield return Ev("response.content_part.done",
                $"{{\"type\":\"response.content_part.done\",\"sequence_number\":{_seq++},\"item_id\":{Enc(_itemId)},\"output_index\":{_outputIndex},\"content_index\":0,\"part\":{{\"type\":\"output_text\",\"text\":{Enc(_textBuffer)},\"annotations\":[]}}}}");
            var msgItem = MessageItem(status: "completed", text: _textBuffer);
            _completedItems.Add(new CompletedOutputItem(
                msgItem, _nativeOutputIndexForOpenBlock));
            yield return Ev("response.output_item.done",
                $"{{\"type\":\"response.output_item.done\",\"sequence_number\":{_seq++},\"output_index\":{_outputIndex},\"item\":{msgItem}}}");
        }
        _currentBlockType = null;
        _argsBuffer = "";
        _textBuffer = "";
        _toolNamespace = "";
        _toolIsCustom = false;
        _customToolCallId = "";
        _nativeOutputIndexForOpenBlock = null;
    }

    private string MessageItem(string status, string? text)
    {
        var content = text is null
            ? "[]"
            : $"[{{\"type\":\"output_text\",\"text\":{Enc(text)},\"annotations\":[]}}]";
        return $"{{\"type\":\"message\",\"id\":{Enc(_itemId)},\"role\":\"assistant\",\"status\":{Enc(status)},\"content\":{content}}}";
    }

    /// <summary>
    /// Build the Codex-facing tool-call output item. A CUSTOM (grammar) tool — exec —
    /// is emitted as <c>{type:"custom_tool_call", call_id, [namespace,] name, input}</c>
    /// (codex 0.144.1's exec handler requires the Custom payload; a function_call is
    /// rejected as an "incompatible payload"). A plain function tool is
    /// <c>{type:"function_call", call_id, [namespace,] name, arguments}</c>. Both forms
    /// carry <c>namespace</c> when the block has one — per openai/codex
    /// <c>ResponseItem.ts</c>, <c>custom_tool_call</c> also has a <c>namespace?</c> field.
    /// Today exec is never namespaced, so the custom+namespace combination doesn't arise;
    /// but emitting it on both forms means a future namespaced custom tool round-trips its
    /// namespace instead of silently dropping it (which would 400 the echo turn).
    /// <paramref name="itemId"/> is the item's <c>id</c>: a deterministic <c>ctc_</c>
    /// synthesis on the in-progress event (the real id isn't known until block-stop) and
    /// the REAL captured upstream <c>ctc_</c> id on the completed event — the id Codex
    /// stores and echoes next turn, which Copilot requires to begin with <c>ctc</c>.
    /// </summary>
    private string ToolCallItem(string status, string itemId)
    {
        var nsField = _toolNamespace.Length > 0 ? $"\"namespace\":{Enc(_toolNamespace)}," : "";
        return _toolIsCustom
            ? $"{{\"type\":\"custom_tool_call\",\"id\":{Enc(itemId)},\"call_id\":{Enc(_toolCallId)},{nsField}\"name\":{Enc(_toolName)},\"input\":{Enc(_argsBuffer)},\"status\":{Enc(status)}}}"
            : $"{{\"type\":\"function_call\",\"id\":{Enc(itemId)},\"call_id\":{Enc(_toolCallId)},{nsField}\"name\":{Enc(_toolName)},\"arguments\":{Enc(_argsBuffer)},\"status\":{Enc(status)}}}";
    }

    /// <summary>
    /// Deterministically synthesize a `ctc_`-prefixed item id for a custom_tool_call
    /// when T3 captured no real upstream id. Derived from the call_id (already unique
    /// per tool call) so the value is stable and collision-free without any RNG
    /// (which AOT + resumable determinism forbid). Copilot's /responses only checks
    /// the `ctc` PREFIX on the echoed id, not that it equals the original, so a
    /// synthesized id is accepted. The `call_` prefix (if present) is stripped to
    /// avoid a redundant token; a bare or empty call_id still yields a `ctc_`-prefixed
    /// value.
    /// </summary>
    private static string SynthesizeCtcId(string callId)
    {
        var suffix = callId.StartsWith("call_", StringComparison.Ordinal)
            ? callId["call_".Length..]
            : callId;
        return suffix.Length > 0 ? "ctc_" + suffix : "ctc_bridge";
    }

    private string ResponseEnvelope(string eventType, string status) =>
        $"{{\"type\":{Enc(eventType)},\"sequence_number\":{_seq++},\"response\":{{\"id\":\"resp_bridge\",\"object\":\"response\",\"status\":{Enc(status)},\"model\":{Enc(_model)},\"output\":[]}}}}";

    private string TerminalEnvelope(string eventType, string? incompleteReason)
    {
        var output = "[" + string.Join(",", _completedItems.Select(static item => item.Json)) + "]";
        // Legacy IR uses max_tokens and retains its existing terminal envelope.
        var status = incompleteReason is not null || _stopReason == "max_tokens" ? "incomplete" : "completed";
        var details = incompleteReason is null ? "" : $",\"incomplete_details\":{{\"reason\":{Enc(incompleteReason)}}}";
        return $"{{\"type\":{Enc(eventType)},\"sequence_number\":{_seq++},\"response\":{{\"id\":\"resp_bridge\",\"object\":\"response\",\"status\":{Enc(status)},\"model\":{Enc(_model)},\"output\":{output},\"usage\":{UsageJson()}{details}}}}}";
    }

    private string FailedEnvelope()
    {
        // Honest failure terminal. Codex's parser models response.failed; carry
        // whatever output was assembled before the failure plus an error object.
        var output = "[" + string.Join(",", _completedItems.Select(static item => item.Json)) + "]";
        return $"{{\"type\":\"response.failed\",\"sequence_number\":{_seq++},\"response\":{{\"id\":\"resp_bridge\",\"object\":\"response\",\"status\":\"failed\",\"model\":{Enc(_model)},\"output\":{output},\"error\":{{\"code\":{Enc(_failureCode)},\"message\":{Enc(_failureMessage)}}},\"usage\":{UsageJson()}}}}}";
    }

    private string UsageJson() =>
        // Codex's ResponseCompleted parser REQUIRES total_tokens (and tolerates the
        // *_details sub-objects); omitting total_tokens makes it reject the terminal
        // with "missing field `total_tokens`" and reconnect-loop. Mirror the real
        // Copilot /responses usage shape (responses-sse fixtures), restoring the
        // cached/reasoning sub-counts T3 carried — without them Codex reports 0%
        // prompt cache even when Copilot served the prefix from cache. cached is a
        // subset of input_tokens, reasoning a subset of output_tokens, so neither
        // affects total_tokens (= input + output).
        $"{{\"input_tokens\":{_inputTokens},\"input_tokens_details\":{{\"cached_tokens\":{_cachedInputTokens}}},"
        + $"\"output_tokens\":{_outputTokens},\"output_tokens_details\":{{\"reasoning_tokens\":{_reasoningOutputTokens}}},"
        + $"\"total_tokens\":{_inputTokens + _outputTokens}}}";

    private bool IsFailed() => _stopReason == FailedStopReason;

    private static SseItem<string> Ev(string eventType, string data) => new(data, eventType);

    private static string Enc(string s) => Strategies.Codex.CodexJson.EncodeString(s);
}

internal static class ResponsesTerminalReason
{
    internal static string? FromStopReason(string? stopReason) => stopReason switch
    {
        "max_output_tokens" => "max_output_tokens",
        "content_filter" => "content_filter",
        _ => null,
    };
}
