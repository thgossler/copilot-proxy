# API Compatibility

## Endpoint matrix

| Endpoint                    | Status                                         |
| --------------------------- | ---------------------------------------------- |
| `/v1/models`                | OpenAI model list by default; Anthropic shape when negotiated. |
| `/v1/chat/completions`      | Buffered and streaming chat, tools, images, sampling, usage, and errors. |
| `/v1/completions`           | Legacy single-prompt completions, buffered and streaming. |
| `/v1/responses`             | Buffered and streaming Responses API, reasoning items, and function calls. |
| `/v1/messages`              | Anthropic Messages API, thinking, tools, images, and streaming. |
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
The proxy disables Copilot shell, filesystem, web, MCP, and other built-in
runtime tools for each request.

When the model calls a declared tool, the SDK pauses at an external-tool
boundary. The proxy returns that request in the client's native format:

- OpenAI: `message.tool_calls`
- Anthropic: `tool_use` content blocks
- Responses: `function_call` output items

The proxy never executes client tools. Clients execute the tool, append the
result, and send the full conversation again.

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

- token/output limits as best-effort system guidance; the Microsoft Copilot SDK
  does not expose stable typed generation-limit controls
- stop sequences as best-effort system guidance
- tool choice
- JSON/object response constraints
- `reasoning_effort`
- Anthropic `thinking` configuration
- prefixed `x-copilot-forward-*` request headers

`temperature`, `top_p`, and `seed` are accepted for OpenAI request compatibility
but are not forwarded to GitHub Copilot because the stable SDK transport does
not expose them.

## Stateless behavior

Each API request creates a fresh Copilot SDK session. It is deleted after the
response. `previous_response_id` is rejected because the proxy does not retain
conversation state on the server.
