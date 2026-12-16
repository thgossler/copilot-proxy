# Local Complexity-Based Auto-Routing

## Status

Implemented. This document describes the shipped configuration, model asset, routing behavior, and validation workflow.

## Goals

When a compatible endpoint receives `model: "router"`, Copilot Proxy should route the request to one of three configured capability tiers using a local, in-process ONNX classifier and deterministic conversation escalation rules.

The model name `router` is intentionally distinct from the GitHub Copilot SDK model ID `auto`. `auto` remains available as an upstream Copilot model option when the selected provider is Copilot and routes only among cloud models available to that SDK/account. `router` is the proxy-owned virtual model and can additionally route between Copilot cloud models and custom local OpenAI-compatible models.

The feature supports three operating modes:

- **Copilot-only routing:** route between low, middle, and high-capability models available through the Microsoft Copilot SDK. This retains normal Copilot authentication and model discovery.
- **Local-only routing:** route between models exposed by a custom OpenAI-compatible endpoint without requiring a Copilot login or starting the Copilot runtime.
- **Mixed routing:** route each tier independently to either the Copilot provider or a custom OpenAI-compatible provider, allowing local zero-cost models and paid cloud models in one policy.

Auto-routing is opt-in. Existing proxy startup, releases, request behavior, and model discovery remain unchanged when it is disabled. If only one routable target is configured, the proxy logs a warning and disables auto-routing rather than failing startup.

The strong-model win-probability concept and the `routellm/bert_gpt4_augmented` checkpoint come from the RouteLLM project and its paper, *RouteLLM: Learning to Route LLMs with Preference Data*. The checkpoint is Apache-2.0 licensed. Full credits and BibTeX are in [Third-Party Notices](../THIRD_PARTY_NOTICES.md); Copilot Proxy's .NET integration and surrounding policy are independent implementation work.

## Non-goals

- No prompt content is sent to a remote complexity classifier.
- No model is downloaded unless auto-routing is enabled and no usable local router model is available.
- No always-on background update service is planned.
- No conversation history is retained beyond the bounded state needed for optional sticky routing.
- The router does not execute tools, alter tool declarations, or replay a request with another model after an upstream error.
- A scoring failure does not crash the proxy; it uses the configured fallback target.

## Endpoint Scope

The same routing abstraction is used by all generation endpoints:

- OpenAI `/v1/chat/completions`
- OpenAI `/v1/completions`
- OpenAI `/v1/responses`
- Anthropic `/v1/messages`

`/v1/models` lists `router` when proxy routing is active. It may also list the upstream Copilot `auto` model when the Copilot catalog exposes it. Token-count, embeddings, and image-generation behavior remains unchanged unless a separate design adds those capabilities.

Protocol adapters parse requests into a shared routing input. The router then selects a provider and target model. Provider dispatch remains protocol-specific so streaming formats, tool calls, usage, and error envelopes retain existing compatibility.

## Usage

Copilot-only routing uses the native Copilot SDK for every tier:

```text
dotnet run --project CopilotProxy -- \
  --auto-routing \
  --auto-routing-low copilot:gpt-4.1 \
  --auto-routing-middle copilot:gpt-5-mini \
  --auto-routing-high copilot:claude-sonnet-4.5
```

Local-only routing does not start or authenticate the Copilot runtime:

```text
dotnet run --project CopilotProxy -- \
  --auto-routing \
  --auto-routing-low custom:qwen-small \
  --auto-routing-middle custom:qwen-medium \
  --auto-routing-high custom:qwen-large \
  --custom-provider-base-url http://127.0.0.1:8000/v1 \
  --custom-provider-api-key local
```

Mixed routing selects Copilot or the local provider independently for each tier:

```text
dotnet run --project CopilotProxy -- \
  --auto-routing \
  --auto-routing-low custom:qwen-coder \
  --auto-routing-middle copilot:gpt-5-mini \
  --auto-routing-high copilot:claude-sonnet-4.5 \
  --custom-provider-base-url http://127.0.0.1:8000/v1
```

Clients select the proxy router with `"model": "router"`. Clients that send `"model": "auto"` bypass this router and use the GitHub Copilot SDK's native cloud-only model selection. `auto` cannot represent local OpenAI-compatible models.

### Example: local Splash with Qwen4-35B-A3B-4bit

Point the custom provider at the OpenAI-compatible base URL exposed by your local Splash instance. The exact model ID must match Splash's `/v1/models` response; this example uses the requested deployment label as-is.

```text
export COPILOT_PROXY_CUSTOM_API_KEY=local

dotnet run --project CopilotProxy -- \
  --auto-routing \
  --auto-routing-low custom:Qwen4-35B-A3B-4bit \
  --auto-routing-middle copilot:gpt-5-mini \
  --auto-routing-high copilot:claude-sonnet-4.5 \
  --custom-provider-base-url http://127.0.0.1:8080/v1 \
  --auto-routing-low-context-tokens 262144
```

The low tier stays local. Requests escalated to middle or high use GitHub Copilot. If every target uses the same single model, configure it as a regular Custom Provider instead; a `router` policy with only one distinct target is disabled with a warning.

### Example: OpenRouter with DeepSeek

OpenRouter is another OpenAI-compatible custom provider. Set its API key in the environment and combine the requested DeepSeek model with a distinct Copilot tier so the router has a real choice:

```text
export COPILOT_PROXY_CUSTOM_API_KEY="$OPENROUTER_API_KEY"

dotnet run --project CopilotProxy -- \
  --auto-routing \
  --auto-routing-low custom:deepseek/deepseek-v4.1-flash-1214 \
  --auto-routing-middle copilot:gpt-5-mini \
  --auto-routing-high copilot:claude-sonnet-4.5 \
  --custom-provider-base-url https://openrouter.ai/api/v1 \
  --custom-provider-header HTTP-Referer=https://localhost \
  --custom-provider-header X-Title=Copilot-Proxy
```

OpenRouter model availability and IDs can change. Confirm the requested ID in its current model catalog before use. Do not place the OpenRouter key directly in generated shell scripts or service definitions when an environment-backed key is available.

### Example: Luna, Terra, and Sol through the Anthropic API

Anthropic-compatible clients can select a router whose three tiers are Copilot SDK models.

```text
dotnet run --project CopilotProxy -- \
  --auto-routing \
  --auto-routing-low copilot:gpt-6-luna \
  --auto-routing-middle copilot:gpt-6.1-terra \
  --auto-routing-high copilot:gpt-6.2-sol \
  --auto-routing-low-context-tokens 262144 \
  --auto-routing-middle-context-tokens 819200 \
  --auto-routing-high-context-tokens 1048576
```

Then send an Anthropic Messages request to the proxy's router model:

```bash
curl http://127.0.0.1:31415/v1/messages \
  -H 'content-type: application/json' \
  -H 'anthropic-version: 2023-06-01' \
  -d '{
    "model": "router",
    "max_tokens": 4096,
    "metadata": { "conversation_id": "luna-terra-sol-demo" },
    "messages": [
      { "role": "user", "content": "Compare these models' likely roles in a tiered workflow." }
    ]
  }'
```

These IDs refer to the GitHub Copilot SDK model catalog. Confirm that the signed-in account exposes `gpt-6-luna`, `gpt-6.1-terra`, and `gpt-6.2-sol` before starting the proxy.

## Configuration UX

### Zero-file CLI mode

Users can configure a simple policy entirely with CLI arguments. No configuration file is created in this mode.

Supported options are:

```text
--auto-routing
--auto-routing-virtual-model router
--auto-routing-low copilot:<model-id>
--auto-routing-middle copilot:<model-id>
--auto-routing-high copilot:<model-id>
--custom-provider-base-url <origin-or-v1-url>
--custom-provider-api-key <secret>
--custom-provider-bearer-token <secret>
--custom-provider-header KEY=VALUE
--auto-routing-init [path]
--auto-routing-threshold-low-middle <0..1>
--auto-routing-threshold-middle-high <0..1>
--auto-routing-fallback middle|high|low
--auto-routing-low-context-tokens <tokens>
--auto-routing-middle-context-tokens <tokens>
--auto-routing-high-context-tokens <tokens>
--auto-routing-context-overflow promote|error
--auto-routing-output-reserve-tokens <tokens>
--auto-routing-model-path <file>
--auto-routing-vocab-path <file>
--auto-routing-metadata-path <file>
--auto-routing-config <path>
--update-model
```

Targets use an explicit provider-qualified form such as `copilot:<model-id>` or `custom:<model-id>`. This avoids guessing a provider from arbitrary model-name prefixes.

Auto-routing uses `--custom-provider-base-url`, `--custom-provider-api-key`, `--custom-provider-bearer-token`, and `--custom-provider-header` for the `custom:` provider. With auto-routing enabled, these connection values configure direct custom-target dispatch and are not installed as a process-wide provider configuration on Copilot sessions. `COPILOT_PROXY_CUSTOM_BASE_URL`, `COPILOT_PROXY_CUSTOM_API_KEY`, and `COPILOT_PROXY_CUSTOM_BEARER_TOKEN` provide environment-backed equivalents. Outside auto-routing, the options configure every Copilot SDK session through the Custom Provider.

### Configuration file mode

`--auto-routing-config <path>` reads an explicit file. Without an explicit path, the proxy does not create a file merely because the application starts.

The executable creates `~/.copilot-proxy/auto-routing.json` only when the user runs `--auto-routing-init` without a path, or writes to the supplied path when one is provided. Service installation can persist the equivalent policy in its existing protected service configuration. Ordinary startup never creates the file. A creation notice is written to stderr and includes the absolute path and permissions.

The generated file uses restrictive permissions consistent with the existing service configuration store. API keys should be supplied through environment-variable references where possible and must never be logged.

Precedence, from highest to lowest, is:

1. Explicit CLI values and credential environment variables.
2. Explicit or generated auto-routing configuration.
3. Built-in defaults.

Example configuration:

```json
{
  "enabled": true,
  "virtualModel": "router",
  "routerModel": {
    "modelPath": "~/.copilot-proxy/router/model_quantized.onnx",
    "vocabPath": "~/.copilot-proxy/router/tokenizer.json",
    "metadataPath": "~/.copilot-proxy/router/router-metadata.json",
    "maxSequenceLength": 512,
    "intraOpThreads": 1
  },
  "targets": {
    "low": {
      "provider": "custom",
      "model": "qwen-coder",
      "contextWindowTokens": 262144
    },
    "middle": {
      "provider": "copilot",
      "model": "gpt-5-mini",
      "contextWindowTokens": 819200
    },
    "high": {
      "provider": "copilot",
      "model": "gpt-5",
      "contextWindowTokens": 1048576
    }
  },
  "providers": {
    "custom": {
      "baseUrl": "http://127.0.0.1:8000/v1",
      "apiKeyEnvironment": "COPILOT_PROXY_CUSTOM_API_KEY"
    }
  },
  "thresholds": {
    "lowToMiddle": 0.35,
    "middleToHigh": 0.40
  },
  "context": {
    "enabled": true,
    "overflowBehavior": "promote",
    "defaultOutputReserveTokens": 4096,
    "tokenSafetyMarginPercent": 5
  },
  "fallbackTier": "middle",
  "escalation": {
    "enabled": true,
    "maxLowTurns": 3,
    "maxMiddleTurns": 6,
    "sticky": true,
    "retryKeywords": [
      "still failing",
      "same error",
      "didn't work",
      "does not work",
      "try again",
      "wrong"
    ],
    "conversationTtl": "01:00:00",
    "maxCachedConversations": 1024
  },
  "download": {
    "enabled": true,
    "releaseChannel": "stable",
    "timeout": "00:05:00"
  }
}
```

Threshold defaults were calibrated against the quantized model using the representative simple and complex coding prompts. The low-to-middle threshold is `0.35`; the middle-to-high threshold is `0.40`. Model IDs remain entirely user-configurable and are validated against the selected provider at request time.

## Target Validation and Runtime Modes

At startup, target configuration is normalized into `(tier, provider, model)` records.

Validation rules:

- A configuration with fewer than two distinct routable targets logs a warning and disables auto-routing.
- Duplicate target models are allowed across tiers, but must not count as distinct routing choices.
- An absent low or middle target is omitted from routing. Threshold selection uses the configured tiers that exist.
- `fallbackTier` selects a configured middle target by default, otherwise high. It can be explicitly set to any configured tier.
- If no valid fallback target exists, auto-routing is disabled with a warning.
- A tier's `contextWindowTokens` is a total prompt-plus-output budget. If omitted, the proxy does not enforce a capacity assumption for that target.

### Context-window handling

The normalized request is token-estimated with the existing proxy tokenizer, including messages, system prompts, tools, schemas, per-message framing, and a conservative image allowance. The estimate receives a default 5% `tokenSafetyMarginPercent` because the exact tokenizer can vary by custom provider. The router reserves the explicit `max_tokens`/`max_completion_tokens` value, or at least `defaultOutputReserveTokens` when no output limit was supplied.

Context capacity is a hard constraint applied after difficulty, sticky, retry, turn-depth, or fallback selection. With the default `promote` behavior, a request that scores low but needs 300,000 tokens plus reserve cannot enter a 256k low model; it is promoted to the smallest configured higher tier that fits, such as an 800k middle model. Routing reason headers then use a `*-context-promotion` reason. If no configured higher tier can fit, or strict `error` behavior is selected, the proxy returns `context_length_exceeded` instead of truncating or switching to an unverified target.

The router deliberately does not silently compact or summarize conversation history. Automatic compression can remove tool results, constraints, citations, or subtle debugging state while hiding that mutation from the client. Reasonable explicit alternatives are:

1. Let the client compact and resend history. This matches the proxy's stateless design.
2. Promote to a larger-context tier when one is configured, which is the default.
3. Use strict `error` mode and let the caller choose whether to summarize, reset, or switch models.
4. Implement an explicitly visible summarization stage as a separate future feature with its own model, policy, telemetry, and client opt-in.

For the 1M/800k/256k example, the recommended default is therefore `high=1048576`, `middle=819200`, `low=262144`, `overflowBehavior=promote`. A 500k request cannot move from a previously selected high tier down to low because the retained history does not fit low; it can remain on high, or a fresh low-scoring request can be promoted to middle. Once the client explicitly compacts a conversation, the normal score may select low again. A tier's context value should represent the provider's effective input-plus-output limit, not a marketing-only maximum if the provider applies a smaller request limit.

Startup is provider-aware:

- **Local-only:** the Copilot SDK client is not started and no Copilot login is required.
- **Copilot-only:** the existing authenticated Copilot runtime starts normally.
- **Mixed:** the Copilot runtime starts lazily on the first Copilot-targeted request, while local requests can proceed without a Copilot login.

This requires separating “construct the host” from “start the Copilot backend.” Existing non-auto-routing behavior continues to start Copilot as it does today.

## Router Model Asset

### Source and export

Add `scripts/export_router_model.py` for repeatable export from:

```text
routellm/bert_gpt4_augmented
```

The script will:

1. Pin an explicit Hugging Face revision rather than depending on a moving `main` branch.
2. Install or validate `optimum[onnxruntime]` and `transformers` in a separate Python environment.
3. Export the `text-classification` model to ONNX.
4. Dynamically quantize it to INT8 with per-channel weights, selecting ARM64, AVX512/VNNI, or AVX2 support in a documented deterministic order.
5. Copy `tokenizer.json`, `sentencepiece.bpe.model`, `tokenizer_config.json`, `config.json`, and the model `LICENSE`.
6. Inspect the ONNX graph and write exact input and output tensor metadata.
7. Verify the model's three-class `id2label` map and encode RouteLLM's BERT score rule in metadata: `softmax(logits)[0]`. Classes 1 and 2 are the tie/strong-win classes combined by RouteLLM. The C# runtime uses the metadata index rather than guessing from label count.
8. Compare original and quantized scores for representative fixtures with a maximum allowed absolute delta of 0.03.
9. Generate `router-metadata.json` containing the source revision, tokenizer settings, model hashes, graph names, dimensions, label mapping, and quantization settings.
10. Run a final integrity check over every generated asset.

### Repository and release storage

The final quantized ONNX model is tracked with Git LFS under `Models/Router/`. Tokenizer/config/metadata files remain ordinary Git files where practical. Add `.gitattributes` rules for the ONNX binary and document `git lfs pull` in development setup.

The pinned revision is `86237e3df400762178ea98379477b8296e66d5e4`. Despite its checkpoint name, it is `XLMRobertaForSequenceClassification`, not a WordPiece BERT model. Its ONNX output has three logits and the tokenizer is SentencePiece/XLM-R. The per-channel INT8 ONNX file is approximately 279 MB; the proposed ~110 MB estimate would imply a materially smaller base model and is not applicable to this checkpoint. The runtime uses `tokenizer.json` through `Microsoft.ML.Tokenizers` for Hugging Face parity.

The source checkout is usable without a network download when LFS content is available. A detected LFS pointer file is treated as missing model content, not as an ONNX file.

A release model bundle is attached to tagged GitHub Releases or distributed as a separate versioned release asset containing:

```text
model_quantized.onnx
LICENSE
sentencepiece.bpe.model
tokenizer.json
tokenizer_config.json
special_tokens_map.json
config.json
router-metadata.json
SHA256SUMS
```

`SHA256SUMS` hashes every payload file. The application trusts only the configured Copilot Proxy GitHub repository and verifies the full set of hashes before atomically promoting files into the per-user cache.

Release CI checks out Git LFS content explicitly, verifies the generated bundle independently from the exporter, and packages the model separately from the existing single-file executable. The executable archives keep their current size profile; users who do not enable auto-routing never need the model bundle.

### Runtime asset resolution

When auto-routing is enabled, asset resolution proceeds in this order:

1. Explicit `--auto-routing-model-path`, vocab path, and metadata path.
2. The directory provided by `--auto-routing-config`, when relative paths are configured there.
3. `Models/Router/` beside the executable.
4. `~/.copilot-proxy/router/` on macOS/Linux or `%USERPROFILE%\.copilot-proxy\router\` on Windows.
5. If no complete, valid bundle exists and download is enabled, download the matching release bundle into a temporary directory, validate it, and atomically promote it to that per-user cache.

The executable never writes a downloaded model into its own installation directory. This matters on Windows where `Program Files` or a signed self-contained executable directory can be read-only to the service account. It first checks explicit paths, the executable-adjacent source/development bundle, and the per-user cache before contacting GitHub, so a valid cache is not downloaded again when the executable directory is absent or non-writable.

The executable reports the resolution source, bundle version, and destination. It never includes the approximately 279 MB model inside the managed single-file archive. Source builds may copy the LFS model bundle to `bin`, but publish explicitly excludes it.

If the model cannot be loaded and the configured fallback target remains available, startup continues in fallback-only mode. Otherwise auto-routing is disabled with a warning rather than producing a fatal configuration error.

### Updating

`--update-model` checks the Copilot Proxy GitHub release model manifest for the current supported router version, downloads only when the installed revision/hash differs, verifies all hashes, then atomically replaces the bundle.

Safeguards:

- Lock updates to prevent concurrent processes from installing the same bundle.
- Retain the previously valid bundle until replacement succeeds.
- Support cancellation during download.
- Limit redirects to HTTPS and reject redirects to unapproved hosts.
- Do not update ordinary proxy binaries with `--update-model`.
- Emit a non-secret, user-visible summary of “already current,” “updated,” or “update failed; retained previous bundle.”
- Permit update failure to leave a valid previous bundle in service.

## In-Process ONNX Scorer

Add the latest stable `Microsoft.ML.OnnxRuntime` package compatible with the project's target framework at implementation time. Reuse the existing `Microsoft.ML.Tokenizers` dependency if its stable API continues to satisfy the exporter metadata; upgrade it only when required and preserve the existing model-token counting behavior.

The singleton `BertDifficultyRouter` service implements `IBertDifficultyRouter` and `IDisposable`. The class name remains aligned with RouteLLM's `bert` router identifier; the pinned checkpoint architecture is XLM-R.

Initialization:

- Parse and validate `router-metadata.json`.
- Create one `SentencePieceTokenizer` from the trusted Hugging Face `tokenizer.json`; an explicitly supplied SentencePiece model file is also accepted.
- Read BOS/EOS IDs from generated metadata and add `<s>` and `</s>` with the XLM-R encoding rule.
- Create one `InferenceSession` with bounded CPU threading and suitable ONNX optimization settings.
- Verify exact graph input/output names, types, ranks, and dimensions.
- Detect whether `token_type_ids` is required and add it only for those graphs.
- Verify the strong-label output index from metadata and configuration.

Inference:

1. Encode the routing text with the XLM-R `SentencePieceTokenizer`.
2. Add XLM-R BOS and EOS token IDs exactly once from metadata.
3. Truncate to `MaxSequenceLength - 2` content tokens so BOS/EOS are preserved.
4. Build `DenseTensor<long>` values for model IDs, attention masks, and optional token-type IDs.
5. Run the session synchronously on a bounded execution path; do not create an unbounded task for CPU inference.
6. Read the verified three-class logits.
7. Return a numerically stable softmax probability for metadata's strong label index, currently class 0.
8. Return timing separately from the score so routing logs remain measurable.

The scorer serializes tokenizer/session use through a semaphore, bounds CPU threading, and measures router latency separately from downstream inference.

## Prompt and Conversation Input

The classifier input is the latest user turn plus a bounded structured summary of recent conversation state. This is intentionally not the entire raw conversation.

Inputs include:

- Latest user text.
- Whether tools are active.
- Number of prior user turns.
- Whether a prior assistant turn used the middle or high tier.
- A bounded recent error/result signal when represented in tool messages.
- Whether the latest request is a retry according to configured keywords.

System prompts and full prior assistant code are not fed into the classifier by default. This preserves a prompt shape close to RouteLLM’s sequence-classification use while deterministic escalation handles conversation state. Multimodal attachment markers are retained as short text markers; binary image content is not tokenized by the classifier.

## Resolution Rules

Resolution order is deterministic:

1. If the request explicitly selects the sticky conversation ID and cached state is middle/high, retain that tier.
2. If assistant history carries valid proxy routing metadata for the high tier, use high.
3. If the latest user content contains a configured retry phrase, escalate directly to high.
4. If user-turn counts exceed tier-specific limits, escalate to at least middle or high according to policy.
5. Otherwise, score the constructed routing prompt.
6. Select low below `lowToMiddle`, middle from `lowToMiddle` through `middleToHigh`, and high at or above `middleToHigh`.
7. If scoring is unavailable or throws, select configured middle; if no middle target exists, select high; if neither exists, select the explicitly configured fallback among available targets.

When fewer than three tiers are configured, thresholds are compacted without changing their semantic order. For example, low/high configurations use a single effective threshold. One-target configurations disable auto-routing with a warning.

A high or escalated target remains sticky for subsequent requests when enabled. Sticky state expires after a bounded TTL, is bounded by entry count, and is never persisted to disk.

## Sticky Conversation Identity

Support the following identity sources, in descending priority:

1. `X-Copilot-Proxy-Conversation-Id` request header.
2. A configured OpenAI/Anthropic metadata field echoed by the client.
3. A SHA-256 conversation-history fingerprint computed from role, normalized content, and tool-call identity, excluding attachment bytes.

Do not place conversation content or hashes derived from sensitive content in logs. A client-provided ID is treated as an opaque cache key and is length-limited.

Sticky routing is a convenience and escalation safeguard, not a server-side conversation authority. Full conversation history still comes from the client on each request.

## Provider Dispatch

Introduce a shared resolved-target dispatcher:

```text
IAutoModelResolver -> AutoRoutingDecision -> IUpstreamDispatcher
```

### Copilot SDK provider

For Copilot targets:

- Validate the selected model through the Copilot model catalog.
- Rewrite the protocol-neutral `CopilotChatRequest.Model` to the resolved ID.
- Keep model normalization, reasoning options, tools, system prompts, native history, and streaming behavior unchanged.
- Do not use global Custom Provider when the selected target is intended for Copilot.

### OpenAI-compatible provider

For custom OpenAI targets, one provider declaration supports OpenAI Chat Completions as the canonical wire API. Every public generation endpoint maps through the protocol-neutral request shape before that provider is called:

- Chat Completions requests retain OpenAI-native fields and rewrite the top-level `model` property structurally with `JsonNode` or an equivalent JSON API.
- Legacy Completions, Responses API, and Anthropic Messages requests are translated to OpenAI Chat Completions for the custom provider, then its result and streaming chunks are translated back to the client's original protocol.
- Responses features without a protocol-neutral representation remain an explicit capability error instead of silently dropping behavior.
- Tool calls, tool results, reasoning where supported, usage, finish reasons, and stream termination are mapped in both directions.
- Use a dedicated typed `HttpClient` with configured timeout and connection behavior.
- Add configured credentials and headers only to the upstream request.
- Never forward the proxy access key or inbound `Authorization` header unless the configured provider explicitly reuses that value.
- Preserve upstream status, content type, streaming body, and safe response headers where the protocol is OpenAI Chat Completions end to end.
- Strip hop-by-hop headers and untrusted routing headers from upstream responses.

Direct HTTP dispatch through this adapter is used rather than Copilot SDK Custom Provider so mixed routing can select Copilot and custom endpoints per request without mutating global session configuration. A local provider therefore needs only a working Chat Completions implementation to serve all public generation endpoints, subject to the explicitly documented feature mappings.

## Observability

Before headers or streaming begin, auto-routed responses expose:

- `X-Proxy-Routed-Provider`
- `X-Proxy-Routed-Tier`
- `X-Proxy-Routed-Model`
- `X-Proxy-Route-Reason`
- `X-Proxy-Difficulty-Score`
- `X-Proxy-Router-Latency-Ms`

The reason is a bounded value such as `score`, `retry-keyword`, `turn-limit`, `sticky`, or `fallback`.

Information-level routing logs include provider, tier, model, score when available, reason, and latency. Prompt text, credentials, complete conversation hashes, and upstream secrets are excluded. CORS exposes the new routing headers.

`/health` reports whether auto-routing is enabled, its virtual model, and whether its policy uses Copilot, but never reveals credentials or full endpoint configuration. `GET /v1/models` includes `router` when active and may independently include Copilot's catalog-provided `auto` model.

## Backward Compatibility

- Auto-routing remains disabled unless explicitly enabled.
- `model: "auto"` is reserved for the Copilot SDK's native cloud-model router and bypasses the proxy resolver.
- `model: "router"` is the proxy-owned virtual model and is the only OpenAI/Anthropic request model intercepted by the proxy resolver.
- Existing requests with other concrete model names bypass the resolver.
- Existing global Custom Provider, Azure Foundry, GHES, and Copilot-only modes retain current behavior.
- Azure Foundry remains a separate passthrough provider unless it is later generalized into a named provider.
- A request for `model: "router"` while routing is disabled returns the same model-not-found error class as another unavailable virtual model.
- A request for `model: "auto"` is resolved only through the normal Copilot model catalog and retains Copilot's native cloud-only auto routing semantics.
- Existing service configuration remains deserializable; new auto-routing properties have defaults.

## Testing Plan

### Unit tests

- Low, middle, and high threshold boundaries.
- Missing low or middle tiers.
- One-target disablement with warning/no exception.
- Fallback default and explicit fallback selection.
- Retry keywords with case-insensitive matching.
- User-turn escalation by configured tier.
- Sticky routing from header, metadata, and history fingerprint.
- Sticky expiry and entry-count eviction.
- Tokenization with `[CLS]`/`[SEP]`, truncation, attention masks, and optional token types.
- Stable softmax and verified strong-label index selection.
- Scorer initialization failure and inference failure fallback.
- Rewriting only the JSON `model` property.
- Secret redaction and header forwarding policy.

### Integration tests with fake providers

- A simple email-regex prompt selects low through a fake scorer.
- A lock-free ring-buffer prompt selects high through a fake scorer.
- Retry text and turn depth escalate without invoking the scorer.
- A subsequent request remains sticky on the escalated tier.
- Copilot target requests reach the fake `ICopilotBackend` with the resolved model.
- OpenAI target requests reach a local fake upstream and preserve streaming.
- OpenAI, Responses, legacy Completions, and Anthropic requests receive routing headers for `router` requests.
- `/v1/models` exposes `router` only when enabled and usable, while Copilot's catalog-provided `auto` remains independent.
- `model: "auto"` bypasses the proxy resolver and reaches the Copilot SDK unchanged.
- Local-only host construction does not require a started or authenticated Copilot backend.
- Mixed mode allows local requests while Copilot authentication is unavailable, then reports a targeted error only for Copilot tiers.

### Real-model calibration test

An opt-in test uses the actual exported model and the exported metadata. It checks:

- Both approved sample prompts produce finite scores in `[0, 1]`.
- The complex prompt score is materially higher than the simple prompt score.
- A fixed scoring fixture remains within a reviewed tolerance.
- The graph and metadata agree on names, dimensions, and label mapping.

The exact expected tier for real-model prompts remains a calibration assertion, not a brittle prerequisite for ordinary unit test runs.

### Packaging and download tests

- A normal repository checkout without enabled auto-routing has no download side effect.
- LFS pointer files are rejected as model assets.
- A corrupt download is deleted and the previous bundle remains active.
- A checksum mismatch cannot be promoted.
- Concurrent `--update-model` operations use one installation lock.
- RID-specific single-file publishes start with auto-routing disabled.
- A published executable can download, verify, and use a router bundle with no Python or .NET SDK installed.
- `--update-model` is idempotent and reports when no download is needed.

## Implemented Defaults

- Proxy virtual model: `router`
- Copilot-native virtual model: `auto`, passed through without proxy routing
- Targets: `copilot:<model>` or `custom:<model>`
- Custom OpenAI-compatible providers: one existing Custom Provider connection reused by all `custom:` tiers
- Default thresholds: `0.35` low-to-middle and `0.40` middle-to-high
- Fallback: configured middle, otherwise high, unless explicitly overridden
- Retry escalation: directly to high
- Sticky state: enabled, one-hour TTL, maximum 1,024 entries
- `--update-model`: checks the current GitHub release bundle, installs only when needed, then starts the server
- Model artifacts: Git LFS in the repository and a separate `CopilotProxy-Router-Model.zip` release asset

## Validation

The implementation includes:

- 197 passing contract and integration tests in the full solution suite
- Real ONNX Runtime and SentencePiece inference from the checked-in quantized model
- Simple-email-regex-to-low and lock-free-ring-buffer-to-high calibration assertions
- All four generation endpoints routed through both Copilot and fake local-provider paths
- Copilot `auto` bypass regression coverage
- Sticky, retry, turn-depth, fallback, context-promotion, and strict context-overflow tests
- Per-user cache reuse tests for read-only executable locations and Windows-style fallback behavior
- Global Custom Provider conflict validation when Copilot and custom providers coexist in one router policy
- Buffered and streaming custom OpenAI request/response tests
- Checksum, Git LFS pointer, corrupt-bundle, and mocked GitHub installation tests
- RID-specific single-file publish validation with no model bundle copied into the normal release archive
