# API Compatibility

## Endpoint matrix

| Endpoint                    | Status                                         |
| --------------------------- | ---------------------------------------------- |
| `/v1/models`                | OpenAI model list by default, with non-standard `context_window`, `max_prompt_tokens`, and `max_output_tokens` for the default context tier; Anthropic shape when negotiated. |
| `/v1/chat/completions`      | Buffered and streaming chat, tools, images, sampling, usage, and errors. |
| `/v1/completions`           | Legacy single-prompt completions, buffered and streaming. |
| `/v1/responses`             | Buffered and streaming Responses API, reasoning items, and function calls. |
| `/v1/messages`              | Anthropic Messages API, thinking, tools, images, streaming, and Claude Code auto-mode safeguards. |
| `/v1/messages/count_tokens` | Tiktoken-based estimate.                       |
| `/v1/embeddings`            | Azure passthrough only.                        |
| `/v1/images/generations`    | Azure passthrough only.                        |
| `/health`                   | Local health check and configured default model. |

## Streaming

OpenAI chat streams emit terminal `finish_reason` chunks followed by `data:
[DONE]`.

Anthropic streams emit the canonical sequence `message_start` through
`message_stop`, including `thinking_delta` and `input_json_delta` when
applicable.

Responses streams emit the OpenAI event sequence, including reasoning item
events, text events, function-call argument events, and `response.completed`.

## Tool calls

Client tools are registered with the Copilot SDK as non-executable declarations.
They take precedence over Copilot built-in tools with the same name (for example
`bash` or `apply_patch`) and are never deferred behind the runtime's tool search,
so every declared tool stays visible to the model. The proxy disables Copilot
shell, filesystem, web, MCP, and other built-in runtime tools for each request.
Ordinary requests skip runtime permission prompts. Claude Code safeguard requests
instead enable Copilot assisted permission review for the declared tools, while
the proxy still never executes those tools itself.

When the model calls a declared tool, the SDK pauses at an external-tool
boundary. The proxy returns that request in the client's native format:

- OpenAI: `message.tool_calls`
- Anthropic: `tool_use` content blocks
- Responses: `function_call` output items, or `custom_tool_call` items for
  freeform `custom` tools (such as Codex `apply_patch`)

The proxy never executes client tools. Clients execute the tool, append the
result, and send the full conversation again. Anthropic server tools such as
`web_search_*` run on Anthropic's platform and are not offered to the model.

## Claude Code Auto Mode

Claude Code v2.1.345 or later can request server-side auto-mode review through
Anthropic Messages. The client pairs the
`dangerous-tool-use-2026-09-03` beta with a `safeguards` body field containing a
`dangerous_tool_use` classifier context. For this Copilot-backed translated
path, the proxy consumes that context, enables Copilot assisted permission mode,
and supplies the context to its judge. Every returned client tool call is mapped
to an Anthropic verdict keyed by its unchanged tool-use ID.

Non-streaming responses include top-level `safeguard_results`. Streaming
responses put the same field on the final `message_delta` event. Verdicts use
`outcome: "not_flagged"` or `outcome: "flagged"`; flagged results can include the
judge's optional explanation. Calls with no trusted assisted-permission verdict
are flagged instead of being silently allowed. Responses without tool calls carry
an available result with an empty `tool_uses` object.

This bridge lets Claude Code treat the gateway session as server-reviewed and
avoids its separate fallback classifier request. It is still a best-effort
safety classifier, not an operating-system sandbox or a hard authorization
boundary. Azure Foundry requests that use the existing Anthropic passthrough keep
their native request and response fields unchanged.

## Conversation replay and system prompt

The client's system prompt replaces Copilot's built-in agent prompt, so the
model only sees the instructions the client sent.

Earlier turns are imported as native Copilot session history: user messages
with their attachments, assistant messages with tool requests, and tool results
including error status. A request that ends with tool results continues the turn
over that history. Images returned inside tool results follow the tool result as
a user message. Incoming thinking blocks cannot be replayed and are dropped.
Each ordinary API request makes exactly one primary model call. Claude Code
auto-mode safeguard review can add the Copilot runtime's internal assisted-permission
classifier decision to that request. See [Configuration](configuration.md) to
disable native replay.

Attachments also get an inline `[attachment #n: name]` marker in the message
text so the model can refer to them.

## Local image paths

OpenAI image inputs support `data:` URIs, native absolute paths, and local
`file://` URIs. Anthropic image inputs support a `source.type` of `base64`, or a
`source.type` of `url` whose URL is a local `file://` URI. Use file URIs
appropriate to the operating system running the proxy:

| Platform      | File URI example                     |
| ------------- | ------------------------------------ |
| Windows drive | `file:///C:/Users/example/image.png` |
| Windows UNC   | `file://server/share/image.png`      |
| macOS / Linux | `file:///home/example/image.png`     |

`file://localhost/C:/...` is also accepted on Windows. Remote `http(s)` image
URLs are not fetched by the Copilot transport.

## Request settings

The proxy handles:

- token/output limits as native model output limits, clamped to the model's
  maximum; models that reject a lower limit fall back to system guidance.
  Truncated output reports `finish_reason: "length"`, `stop_reason:
  "max_tokens"`, or an `incomplete` Responses status
- stop sequences: streamed and buffered output is cut at the first match, and
  Anthropic responses report `stop_reason: "stop_sequence"`
- tool choice and parallel tool-call preferences (`parallel_tool_calls`,
  `disable_parallel_tool_use`)
- JSON/object response constraints, including Responses `text.format` and
  Anthropic `output_config.format`
- `reasoning_effort`, Responses `reasoning.effort`, Anthropic `thinking`
  (`enabled` budgets map to an effort level, `adaptive` uses the model default)
  and `output_config.effort`; efforts are mapped to the nearest level the model
  supports
- prefixed `x-copilot-forward-*` request headers

Anthropic `document` blocks with text, content, base64, or local `file://`
sources, `search_result` blocks, and images or documents inside `tool_result`
content are supported. Anthropic usage reports `input_tokens` exclusive of
prompt-cache reads and writes, which are reported separately. OpenAI usage
includes cached-token and reasoning-token details. Chat Completions responses
add a non-standard `reasoning_content` field when the model returns reasoning.
`cache_control` markers are ignored because the Copilot runtime manages prompt
caching itself.

`temperature`, `top_p`, and `seed` are accepted for OpenAI request compatibility
but are not forwarded to GitHub Copilot because the stable SDK transport does
not expose them.

## Auto-routing responses

Requests using the proxy-owned `model: "router"` can be dispatched by a
confidence-ranked keyword route with Levenshtein matching, a local semantic
embedding route, or the configured complexity/fallback policy. Keyword routing
runs before semantic and complexity routing. The selected provider and model are
used internally; the normal OpenAI or Anthropic response body remains
provider-compatible.

Auto-routed responses expose these non-sensitive routing headers when the
corresponding data is available:

- `X-Proxy-Routed-Provider`
- `X-Proxy-Routed-Tier`
- `X-Proxy-Routed-Model`
- `X-Proxy-Route-Reason`
- `X-Proxy-Complexity-Score`
- `X-Proxy-Content-Route`
- `X-Proxy-Content-Similarity`
- `X-Proxy-Content-Latency-Ms`
- `X-Proxy-Keyword-Score`
- `X-Proxy-Keyword-Matches`
- `X-Proxy-Keyword-Edit-Distance`
- `X-Proxy-Router-Latency-Ms`

For a path, MCP, or keyword match, `X-Proxy-Routed-Tier` is `content` and the reason
is `path:<route>`, `mcp:<route>`, or `keyword:<route>`. Reuse of an established content target reports
`sticky-content`. See [Local Auto-Routing](auto-routing.md) for precedence,
configuration, matching normalization, and conflict behavior.

## Stateless behavior

Each API request creates a fresh Copilot SDK session. It is deleted after the
response. `previous_response_id` is rejected because the proxy does not retain
conversation state on the server.
