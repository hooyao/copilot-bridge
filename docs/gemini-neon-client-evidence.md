# Gemini 4 Neon client execution evidence

These December 8, 2026 runs tested the bridge implementation at
`ed23dd3b4564b28abd7d3820e9cbca7e59bab0ae`. The excerpts retain client
event types, tool correlation IDs, and outcomes. Prompts, local paths,
credentials, and provider reasoning are omitted. Upstream routing is
reported from the matching bridge traces. Each client independently
produced an `answer.txt` containing `81` and `16031` on separate lines.

## Codex 0.174.0-alpha.17

The headless CLI's stream reported three command executions, then a
completed turn. All three `item.completed` events contained command
output or a successful write.

```jsonl
{"type":"item.completed","item":{"id":"item_2","type":"command_execution","status":"completed","exit_code":0}}
{"type":"item.completed","item":{"id":"item_4","type":"command_execution","status":"completed","exit_code":0}}
{"type":"item.completed","item":{"id":"item_5","type":"command_execution","status":"completed","exit_code":0}}
{"type":"turn.completed"}
```

The app-server client events contained three `item/completed` command
executions and `turn/completed` with `params.turn.status = "completed"`.
The first command's output contained the three inputs. The last command
returned both lines from the answer file.

```jsonl
{"method":"item/completed","params":{"item":{"type":"commandExecution","id":"exec-b2d7ed2a-b7b8-4613-aac3-68ae250df38f","status":"completed","exitCode":0}}}
{"method":"item/completed","params":{"item":{"type":"commandExecution","id":"exec-fbed8f7b-213c-4653-aa3a-836f808f0d5a","status":"completed","exitCode":0}}}
{"method":"item/completed","params":{"item":{"type":"commandExecution","id":"exec-5ed2de0a-9b73-4db4-8ccf-25c0be0e31eb","status":"completed","exitCode":0}}}
{"method":"turn/completed","params":{"turn":{"status":"completed","error":null}}}
```

The app-server dispatch SQLite window covered 15:07:10–15:07:38 UTC.
The bundled read-only reader reported 146 rows and zero router or
dispatch fatals. The log reported a deprecation diagnostic for the
harness multi-agent flag. The corresponding four Chat Completions
requests all selected `gemini-4-neon` and carried zero, one, two, and
three accumulated tool results. On the final request, each call ID was
replayed as the corresponding result's `tool_call_id`.

| Chat tool alias | Replayed call ID |
| --- | --- |
| `collaboration__list_agents` | `call_MHxrbWp4UHhMZ0t3N0hhVTFaTFE` |
| `functions__exec` | `call_MHxvZFR6emxQWDE0M2NZQTdwdTE` |
| `functions__exec` | `call_MHxuMzcyUkM4OVJxOTdNZ013Rjg` |

Native GPT-6.2 Sol through app-server also returned both file values.
Its two command executions completed with exit code 0. Its dispatch DB
covered 15:07:41–15:08:16 UTC with 129 rows and zero router or dispatch
fatals.

## Claude Code 2.1.238

The client stream alternated assistant `tool_use` and user
`tool_result` blocks. The paired IDs below were recorded in the tool use
block's `id` and its result's `tool_use_id`.

| Tool | Paired ID |
| --- | --- |
| Read | `call_MHwwRXBMOGo0TWM1NVc2ZmEwVHM` |
| Write | `call_MHxsaGU3Y29xNmVWYmFWZENJem8` |
| Read | `call_MHxteVZWSkc1aTBMUDVQNHJ3YVA` |

The terminal client event had `type = "result"`, `subtype = "success"`,
and `is_error = false`. The corresponding Chat Completions requests
selected `gemini-4-neon`.

## Gemini CLI 0.72.1

The real CLI used the generated launcher with inherited
`GOOGLE_GENAI_API_VERSION=v1`. It sent the native streaming request to
`/gemini/v1beta/models/gemini-4-neon:streamGenerateContent`. Each
`tool_use` event had a `tool_result` event with the same ID.

| `tool_name` | `tool_id` | Result `status` |
| --- | --- | --- |
| `read_file` | `read_file__call_7863494443939939443` | `success` |
| `write_file` | `write_file__call_18268668955140784003` | `success` |
| `read_file` | `read_file__call_8008381270348195739` | `success` |

The final client `result` event had `status = "success"` and
`stats.tool_calls = 3`. All four upstream Interactions requests
selected `gemini-4-neon`.

## Antigravity CLI 1.5.26

The generated launcher selected the native Gemini provider with the
same inherited `v1` setting. The client logged the following tool step
updates and ended with `event = "result"`, `result.status = "SUCCESS"`.

```jsonl
{"event":"step_update","step_update":{"step_index":2,"state":"DONE","step_type":"tool","tool_name":"read_file"}}
{"event":"step_update","step_update":{"step_index":4,"state":"DONE","step_type":"tool","tool_name":"write_file"}}
{"event":"step_update","step_update":{"step_index":6,"state":"DONE","step_type":"tool","tool_name":"read_file"}}
```

All four native streaming requests used `v1beta` and the corresponding
Interactions requests selected `gemini-4-neon`.

## Pi 1.8.0

The following events were captured on December 8 with the legacy Chat
Completions configuration. The December 9 rerun used `config pi` and the
native Gemini gateway. Its four successful tool events were `read`,
`write`, `edit`, and `read`, followed by a normal stop. The matching
Interactions history contained four function calls, four results, and four
thought signatures. A second run selected GPT-6.2 Sol from the same provider
and completed the same tool chain through Responses.

The client emitted four `tool_execution_end` events with matching start
events and `isError = false`.

| `toolName` | `toolCallId` |
| --- | --- |
| `read` | `call_MHxvNk4xSXJBZTBlWTBVbno1WUY` |
| `write` | `call_MHxUUmIxYUpQY1FtT3JqUmJ4elY` |
| `edit` | `call_MHx5MFZUbWhLZWJYRVRIRWt4OXE` |
| `read` | `call_MHxaTjJvZnVNbjFWcVZsVUF3dTE` |

Four `turn_end` events reported `message.stopReason = "toolUse"`. The
fifth reported `"stop"` and was followed by `agent_end`. Five Chat
Completions requests selected `gemini-4-neon`. The four follow-ups each
retained the preceding tool result and its opaque reasoning state.

Native Claude model support remains **unverified** because the test account
lacks Copilot access to Claude models. See the
[verification report](gemini-neon-verification.md) for rerun commands and
the account limitation.
