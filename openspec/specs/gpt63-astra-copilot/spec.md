# gpt63-astra-copilot Specification

## Purpose
Define the verified GPT-6.3 Astra route, Codex picker capabilities, and Responses media fidelity on GitHub Copilot.

## Requirements
### Requirement: Exact GPT-6.3 Astra Responses support

The bridge SHALL resolve `gpt-6.3-astra` to Copilot Responses using the exact
model identifier. The Codex picker SHALL use a complete official model resource,
offer the fixed effort levels low through max and verified Codex Persistent, and
omit the unsupported Fast tier and Ultra option.

#### Scenario: Catalog supports a live Astra model

- **WHEN** a Codex catalog request resolves an exact Astra that Copilot advertises for Responses
- **THEN** it includes one visible supported Astra row and applies the shared-window rules of the Codex model catalog
- **AND** when the live prompt and total are both 1,050,000 with 128,000 maximum output, both context fields are 1,050,000 and auto-compaction starts at 892,000

#### Scenario: Codex selects Persistent

- **WHEN** Codex sends the official Persistent wire effort `disabled` for Astra
- **THEN** the bridge forwards that value unchanged on the Responses request

### Requirement: Preserve Astra Responses media

The Responses endpoint SHALL preserve native audio and video reference parts in
their message and original order. Client-side video read calls and their results
SHALL retain the provider's call identifier and payload.

#### Scenario: Caller sends native audio and video

- **WHEN** Responses messages include native audio or a video reference alongside text
- **THEN** the upstream message includes those media parts and neighboring text in the same order

#### Scenario: Client supplies frames to a video read call

- **WHEN** Astra emits a client-side video call and the caller returns frames with the matching call identifier
- **THEN** the bridge relays the call and forwards the matching result so Astra can interpret the frames
