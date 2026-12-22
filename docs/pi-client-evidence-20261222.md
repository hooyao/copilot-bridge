# Pi client execution evidence, 2026-12-22

These excerpts come from Pi 1.8.0 and 1.10.0 on Windows x64. The first 17
runs used the live picker with routing overrides disabled. Each ran a real
Pi CLI through a separate bridge process. Pi read 17, 23 and 41, wrote their
sum, appended their product with edit and read the file back. The two
numbers in the readback column were on separate lines.

For the two Chat Completions runs, a local fixture limited Neon's discovery
metadata to the endpoint advertised by the affected login. Pi loaded the
bridge-generated catalog, listed Neon and sent real tool requests through
the native bridge to live Copilot. The fixture changed only discovery.
Both Chat runs and the next three boundary runs used Native AOT. The
other runs used the Debug build. The final run followed the split-row
preference fix, which also has an isolated regression test.

## Backend checks

| Direct probe | Accepted | Rejected |
| --- | --- | --- |
| Neon Chat Completions and Interactions | low, medium, high, xhigh | none, minimal, max |
| MAI Code 2.1 Responses | none, low, medium, high, xhigh, max | minimal, ultra |
| MAI Code 2 Flash Responses | minimal, low, medium, high, xhigh, max | none, ultra |

Replaying the captured streaming Pi requests with only the effort changed
reproduced the HTTP 400 for Flash at none and 2.1 at minimal. Flash returned
a completed stream at low and minimal with local tools. In the separate
hosted search probe Flash rejected minimal and accepted low.

The structured tool image probe sent a red PNG after a real function call.
Repeated 2.1 runs returned Black, Black and Red despite HTTP 200 on both
turns. Flash returned Red. The 2.1 profile therefore keeps tool image
output on the text fallback. This probe does not measure user image input.

## Run manifest excerpts

The UTC suffix identifies each local run. The two counts give successful
Pi tool completions and matching upstream call/result pairs in the last
request. Every completion matched a client start event. The readback
matched the saved file. Each client exited with code zero after four
toolUse messages and a final stop. The excerpts omit paths, identifiers,
prompts, headers and reasoning.

| UTC HHmmss-fff | Pi | Model | Copilot endpoint | Pi effort | Wire effort | Tools/pairs | Readback | Final |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 070429-251 | 1.8 | `gpt-6.2-sol` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070430-579 | 1.8 | `grok-4.7` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070433-314 | 1.8 | `mai-code-2-flash` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070445-588 | 1.8 | `gpt-6-sol` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070448-907 | 1.8 | `gpt-5.6-sol` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070454-315 | 1.8 | `gpt-6-astra` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070502-136 | 1.8 | `gpt-5.3-codex` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070509-767 | 1.8 | `gpt-5.6-luna` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070512-710 | 1.8 | `gemini-4-neon` | `/interactions` | low | low | 4/4 | `81 16031` | stop |
| 070521-599 | 1.8 | `mai-code-2.1` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070528-006 | 1.8 | `gpt-6-luna` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070530-964 | 1.8 | `mai-code-2` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070538-079 | 1.8 | `gpt-6.2-astra` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070544-508 | 1.8 | `gpt-6.3-astra` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070549-059 | 1.8 | `gpt-6.1-sol` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070555-965 | 1.8 | `gpt-5.6-sol-fast` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 070602-967 | 1.8 | `gpt-6.1-terra` | `/responses` | low | low | 4/4 | `81 16031` | stop |
| 071324-894 | 1.8 | `gemini-4-neon` | `/chat/completions` | low | low | 4/4 | `81 16031` | stop |
| 071328-067 | 1.10 | `gemini-4-neon` | `/chat/completions` | xhigh | xhigh | 4/4 | `81 16031` | stop |
| 071448-529 | 1.10 | `gemini-4-neon` | `/interactions` | xhigh | xhigh | 4/4 | `81 16031` | stop |
| 071501-810 | 1.10 | `mai-code-2-flash` | `/responses` | minimal | minimal | 4/4 | `81 16031` | stop |
| 071518-009 | 1.10 | `mai-code-2.1` | `/responses` | off | none | 4/4 | `81 16031` | stop |
| 074803-779 | 1.10 | `gemini-4-neon` | `/interactions` | xhigh | xhigh | 4/4 | `81 16031` | stop |

## Selected Pi event excerpts

### gemini-4-neon at low (071324-894)

```jsonl
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":6}
{"type":"tool_execution_end","toolName":"write","isError":false,"durationMs":3}
{"type":"tool_execution_end","toolName":"edit","isError":false,"durationMs":7}
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":3}
{"type":"message_end","message":{"provider":"copilot-bridge","api":"openai-completions","model":"gemini-4-neon","stopReason":"stop"}}
```

### gemini-4-neon at xhigh (071328-067)

```jsonl
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":8}
{"type":"tool_execution_end","toolName":"write","isError":false,"durationMs":4}
{"type":"tool_execution_end","toolName":"edit","isError":false,"durationMs":7}
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":3}
{"type":"message_end","message":{"provider":"copilot-bridge","api":"openai-completions","model":"gemini-4-neon","stopReason":"stop"}}
```

### gemini-4-neon at xhigh (071448-529)

```jsonl
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":6}
{"type":"tool_execution_end","toolName":"write","isError":false,"durationMs":4}
{"type":"tool_execution_end","toolName":"edit","isError":false,"durationMs":7}
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":3}
{"type":"message_end","message":{"provider":"copilot-bridge","api":"google-generative-ai","model":"gemini-4-neon","stopReason":"stop"}}
```

### mai-code-2-flash at minimal (071501-810)

```jsonl
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":6}
{"type":"tool_execution_end","toolName":"write","isError":false,"durationMs":3}
{"type":"tool_execution_end","toolName":"edit","isError":false,"durationMs":7}
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":3}
{"type":"message_end","message":{"provider":"copilot-bridge","api":"openai-responses","model":"mai-code-2-flash","stopReason":"stop"}}
```

### mai-code-2.1 at off (071518-009)

```jsonl
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":6}
{"type":"tool_execution_end","toolName":"write","isError":false,"durationMs":4}
{"type":"tool_execution_end","toolName":"edit","isError":false,"durationMs":7}
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":3}
{"type":"message_end","message":{"provider":"copilot-bridge","api":"openai-responses","model":"mai-code-2.1","stopReason":"stop"}}
```

### gemini-4-neon at xhigh (074803-779)

```jsonl
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":6}
{"type":"tool_execution_end","toolName":"write","isError":false,"durationMs":3}
{"type":"tool_execution_end","toolName":"edit","isError":false,"durationMs":7}
{"type":"tool_execution_end","toolName":"read","isError":false,"durationMs":4}
{"type":"message_end","message":{"provider":"copilot-bridge","api":"google-generative-ai","model":"gemini-4-neon","stopReason":"stop"}}
```
