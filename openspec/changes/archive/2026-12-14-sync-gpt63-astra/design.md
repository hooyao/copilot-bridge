## Context

OpenAI documents public Responses support for native audio, video understanding,
persistent reasoning, and Fast. Copilot accepts audio and client-side video
calls but rejects background processing and service-tier selectors. Official
Codex resolves the Persistent UI choice to its provider wire value `disabled`.

## Goals / Non-Goals

- Verify the picker, request shapes, and real tool execution against Copilot.
- Preserve native Responses media in the order sent by the caller.
- The bridge supports the Codex Persistent path with its native request shape.
  The public OpenAI background lifecycle still requires upstream support.

## Decisions

1. Pin the complete official Codex resource. The live overlay retains reviewed
   context when Copilot's prompt and output limits exceed its advertised total.
2. Keep fixed efforts and the verified Codex Persistent choice. Fast service
   tiers remain unavailable through Copilot. Leave unsupported Ultra out of the
   picker.
3. Put audio and video references into provider-scoped part data while retaining
   adjacent semantic text in the shared IR. Existing ordered input and native
   response carriers relay the client video tool call and result.

## Risks / Trade-offs

- A later Copilot release can change accepted fields. The live contract compares
  the reviewed Astra snapshot with the backend and exact profile.
- Hosted video needs a file accessible to the upstream service. Client-side
  video has a complete stateless workflow with frame payloads.
