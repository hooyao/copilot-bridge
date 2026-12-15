# GPT-6.3 Astra model reconciliation — 2026-12-14

The Copilot account exposed 41 models. GPT-6.3 Astra was the only new model in
the bridge's existing native Responses scope. All 16 previously registered
Responses IDs were still advertised. MAI-Code 2 Flash had an existing profile.
The account's discovery response omitted Claude models, so no Claude addition
or retirement was established.

## Official sources

- OpenAI documents the exact model ID, fixed reasoning efforts, audio, video,
  public API Persistent reasoning, and Fast. [GPT-6.3 Astra model documentation](https://developers.openai.com/api/docs/models/gpt-6.3-astra)
- GitHub lists GPT-6.3 Astra and MAI-Code 2 Flash in Copilot's supported
  models. [GitHub Copilot supported models](https://docs.github.com/en/copilot/reference/ai-models/supported-models)
- Codex introduced the complete Astra resource at
  `219674a394f68f29af6b2a10225c5bd176c9b74c`. The official source SHA-256 is
  `46a084eb29fd60c0c70794695f30cf0a427f02622e5c5888001bd010de64d8cb`.
  [Pinned OpenAI Codex catalog](https://github.com/openai/codex/blob/219674a394f68f29af6b2a10225c5bd176c9b74c/codex-rs/models-manager/models.json)
- The Codex client maps Persistent to wire effort `disabled`.
  [Codex 0.177.4 effort resolution](https://github.com/openai/codex/blob/rust-v0.177.4/codex-rs/protocol/src/openai_models/reasoning_effort.rs)
- The public audio, video, Persistent, and Fast API guides supply the request
  shapes exercised by local probes. [Audio](https://developers.openai.com/api/docs/guides/audio-understanding)
  [Video](https://developers.openai.com/api/docs/guides/tools-video-understanding)
  [Persistent](https://developers.openai.com/api/docs/guides/persistent-reasoning)
  [Fast](https://developers.openai.com/api/docs/guides/fast-mode)

## Local results

| Capability | Copilot result |
| --- | --- |
| Responses and Code Mode | Exact Responses route completed both tool chains. Direct Chat Completions returned HTTP 400 for the Astra ID. |
| Fixed effort | `low`, `medium`, `high`, `xhigh`, and `max` accepted. Raw `none`, `minimal`, and `ultra` rejected on the exact streaming Codex payload. |
| Codex Persistent | Real app-server selected Persistent, sent `disabled` throughout the tool chain, and completed. |
| Public background Persistent | `background:true` returned HTTP 400. The documented persistent field with a hosted clock in the foreground was rejected. |
| Audio | A spoken WAV sent by real Codex was understood as `velvet orbit seven` and written to a file that Codex read back. |
| Video | A streaming request relayed a real client-side `video_read_call`. The caller returned generated frames using the same call ID, and Astra identified the red frame. A hosted video reference without an accessible file returned a file-unavailable tool result. Successful hosted file processing was unverified. |
| Fast | `fast`, `priority`, and `ultrafast` were rejected by Copilot. The projected picker offers no Fast tier. |
| Structured image tool output | The direct two-turn Responses contract returned HTTP 200 on both turns and recognized the supplied red image. |

The real **Codex 0.177.4** app-server showed one visible exact picker entry
with five fixed effort choices and Persistent. The normal and audio/Persistent
tasks finished with sum **143**, product **107113**, and the expected contents
of the result file. The isolated bridge traces contained **7** and **9** matching
custom tool call/output pairs. Each manifest-selected client SQLite log reported
zero router/dispatch fatals, and both transcripts finished without an aborted
tool. The low run manifest is
`codex-gpt63-astra-low-20261214-030731-737.json` and the Persistent run is
`codex-gpt63-astra-persistent-20261214-030641-468.json`.

Copilot discovery reports 1,050,000 total, 1,050,000 prompt, and 128,000 output.
The December 14 build retained the official Codex limits of 272,000 context,
872,000 maximum, and a null explicit compaction threshold. The projected row
retained the official text, image, and audio modalities. See the
[December 15 shared-window verification](context-window.md) for the revised limits.

The solution built with zero warnings and errors. All 2,111 unit tests and the
10 targeted live tests passed. The from-contract ordered-media test reproduced
the initial failure before the adapter fix. Private client logs and request
traces remain under the local gitignored `tests/behavior-runs/` directory.
