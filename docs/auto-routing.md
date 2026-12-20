# Local Auto-Routing

## Behavior

When a compatible endpoint receives `model: "router"`, Copilot Proxy first checks configured sensitive path prefixes across message and tool-call history. It then applies an existing sticky content target, followed by confident keyword matching and local ONNX embeddings. If no content route wins, it uses the existing local RouteLLM complexity classifier, tier stickiness, and deterministic escalation rules to select one of three configured capability tiers.

The model name `router` is intentionally distinct from the GitHub Copilot SDK model ID `auto`. `auto` remains available as an upstream Copilot model option when the selected provider is Copilot and routes only among cloud models available to that SDK/account. `router` is the proxy-owned virtual model and can additionally route between Copilot cloud models and custom local OpenAI-compatible models.

Path matching, MCP server matching, keyword matching, the semantic ONNX model, and the complexity ONNX model are independently usable. An optional sticky-content policy can keep a conversation on the exact provider/model target selected by a path, MCP, keyword, or semantic route. This can avoid sending an in-progress session to an unwanted provider in either direction, such as a custom provider to company Copilot models, or a local model to public cloud models.

The supported activation modes are:

- **No routing:** no `--auto-routing-complexity` and no `--auto-routing-content`; behavior is unchanged.
- **Complexity-only:** `--auto-routing-complexity` loads RouteLLM and uses tier targets.
- **Content-only:** `--auto-routing-content` evaluates configured paths, MCP servers, and keywords, then loads MiniLM only when a semantic route is configured. Misses and failures use the configured `fallbackTier` unless sticky content mode fails closed.
- **Exact-match content:** routes contain paths, MCP servers, or keywords but no semantic examples, so no embedding model is initialized or downloaded.
- **Combined:** both flags are enabled; sensitive paths and existing sticky content decisions are checked first, followed by keywords, semantic matching, and existing escalation/complexity behavior.

Provider choice is independent of the routing component. Copilot-only, local-only, and mixed target sets all remain supported. Embedding-only local routing requires only the configured custom provider; an inactive tier does not cause unnecessary Copilot startup or credential requirements.

The strong-model win-probability concept and the `routellm/bert_gpt4_augmented` checkpoint come from the RouteLLM project and its paper, *RouteLLM: Learning to Route LLMs with Preference Data*. The checkpoint is Apache-2.0 licensed. Full credits and BibTeX are in [Third-Party Notices](../THIRD_PARTY_NOTICES.md); Copilot Proxy's .NET integration and surrounding policy are independent implementation work.

## Non-goals

- No prompt content is sent to a remote classifier or embedding service. RouteLLM and MiniLM both run locally in process.
- No model is downloaded unless its corresponding routing component is enabled and no usable local bundle is available.
- Content routing embeds the latest user message and at most one prior user turn by default, using configurable character and turn limits.
- With `contentRoutingMatchAllHistory` enabled, keyword and semantic matching inspect all client-supplied conversation messages. Semantic input is processed in bounded chunks so content after the first `maxCharacters` is still evaluated.
- The content model is not a generative model and does not see system prompts, tool declarations, or attachments. It sees assistant/tool history only when the all-history option is enabled.
- Model updates run only when requested through the update commands.
- No conversation history is retained beyond the bounded state needed for optional sticky routing.
- The router does not execute tools, alter tool declarations, or replay a request with another model after an upstream error.
- Complexity scoring failure uses the configured fallback target. When sticky content routing is enabled and the semantic router cannot run, the request fails closed with `content_routing_unavailable` instead of falling through to another provider.

Sticky content routing is a best-effort information-leak prevention measure, not a confidentiality boundary. Content classifiers can miss or disagree, the client can omit or rewrite history, and in-memory sticky state can expire or be evicted. Use provider-level controls, network boundaries, or a dedicated proxy instance when hard isolation is required.

## Endpoint Scope

The same routing abstraction is used by all generation endpoints:

- OpenAI `/v1/chat/completions`
- OpenAI `/v1/completions`
- OpenAI `/v1/responses`
- Anthropic `/v1/messages`

`/v1/models` lists `router` when proxy routing is active. It may also list the upstream Copilot `auto` model when the Copilot catalog exposes it. Token-count, embeddings, and image-generation behavior remain unchanged.

Protocol adapters parse requests into a shared routing input. The router then selects a provider and target model. Provider dispatch remains protocol-specific so streaming formats, tool calls, usage, and error envelopes retain existing compatibility.

## Usage

Copilot-only routing uses the native Copilot SDK for every tier:

```text
dotnet run --project CopilotProxy -- \
  --auto-routing-complexity \
  --auto-routing-complexity-low copilot:gpt-4.1 \
  --auto-routing-complexity-middle copilot:gpt-5-mini \
  --auto-routing-complexity-high copilot:claude-sonnet-4.5
```

Local-only routing does not start or authenticate the Copilot runtime:

```text
dotnet run --project CopilotProxy -- \
  --auto-routing-complexity \
  --auto-routing-complexity-low custom:qwen-small \
  --auto-routing-complexity-middle custom:qwen-medium \
  --auto-routing-complexity-high custom:qwen-large \
  --custom-provider-base-url http://127.0.0.1:8000/v1 \
  --custom-provider-api-key local
```

Mixed routing selects Copilot or the local provider independently for each tier:

```text
dotnet run --project CopilotProxy -- \
  --auto-routing-complexity \
  --auto-routing-complexity-low custom:qwen-coder \
  --auto-routing-complexity-middle copilot:gpt-5-mini \
  --auto-routing-complexity-high copilot:claude-sonnet-4.5 \
  --custom-provider-base-url http://127.0.0.1:8000/v1
```

Clients select the proxy router with `"model": "router"`. Clients that send `"model": "auto"` bypass this router and use the GitHub Copilot SDK's native cloud-only model selection. `auto` cannot represent local OpenAI-compatible models.

### Example: local Splash with Qwen4-35B-A3B-4bit

Point the custom provider at the OpenAI-compatible base URL exposed by your local Splash instance. The exact model ID must match Splash's `/v1/models` response; this example uses the requested deployment label as-is.

```text
export COPILOT_PROXY_CUSTOM_API_KEY=local

dotnet run --project CopilotProxy -- \
  --auto-routing-complexity \
  --auto-routing-complexity-low custom:Qwen4-35B-A3B-4bit \
  --auto-routing-complexity-middle copilot:gpt-5-mini \
  --auto-routing-complexity-high copilot:claude-sonnet-4.5 \
  --custom-provider-base-url http://127.0.0.1:8080/v1 \
  --auto-routing-complexity-low-context-tokens 262144
```

The low tier stays local. Requests escalated to middle or high use GitHub Copilot. If every target uses the same single model, configure it as a regular Custom Provider instead; a `router` policy with only one distinct target is disabled with a warning.

### Example: OpenRouter with DeepSeek

OpenRouter is another OpenAI-compatible custom provider. Set its API key in the environment and combine the requested DeepSeek model with a distinct Copilot tier so the router has a real choice:

```text
export COPILOT_PROXY_CUSTOM_API_KEY="$OPENROUTER_API_KEY"

dotnet run --project CopilotProxy -- \
  --auto-routing-complexity \
  --auto-routing-complexity-low custom:deepseek/deepseek-v4.1-flash-1214 \
  --auto-routing-complexity-middle copilot:gpt-5-mini \
  --auto-routing-complexity-high copilot:claude-sonnet-4.5 \
  --custom-provider-base-url https://openrouter.ai/api/v1 \
  --custom-provider-header HTTP-Referer=https://localhost \
  --custom-provider-header X-Title=Copilot-Proxy
```

OpenRouter model availability and IDs can change. Confirm the requested ID in its current model catalog before use. Do not place the OpenRouter key directly in generated shell scripts or service definitions when an environment-backed key is available.

### Example: Luna, Terra, and Sol through the Anthropic API

Anthropic-compatible clients can select a router whose three tiers are Copilot SDK models.

```text
dotnet run --project CopilotProxy -- \
  --auto-routing-complexity \
  --auto-routing-complexity-low copilot:gpt-6-luna \
  --auto-routing-complexity-middle copilot:gpt-6.1-terra \
  --auto-routing-complexity-high copilot:gpt-6.2-sol \
  --auto-routing-complexity-low-context-tokens 262144 \
  --auto-routing-complexity-middle-context-tokens 819200 \
  --auto-routing-complexity-high-context-tokens 1048576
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

### Keyword and content-vector routing

Content routes live in the same `--auto-routing-config` JSON file as the existing complexity policy. `--auto-routing-content` enables their evaluation; it does not add a second routing file or a remote matching dependency.

A route can define sensitive `paths`, `mcpServers`, deterministic `keywords`, semantic `examples`, or any combination. A path- or MCP-only route can be used without keywords or examples. Each keyword is an object with a required `phrase` and optional `maxEditDistance`; an omitted override inherits the route-level `maxEditDistance`. `minKeywordMatches` controls how many distinct configured keywords must match, and defaults to `1`.

Keyword input is Unicode-normalized, case-insensitive, punctuation-delimited, stop-word filtered, and lightly stemmed. Single-word keywords are compared with prompt tokens. Multiword keywords are compared with same-length token windows. Exact matches score highest; fuzzy matching uses Levenshtein distance and the effective per-keyword limit. A value of `0` means exact matching only. The highest-confidence route wins, with `minMatchMargin` rejecting close route conflicts; an ambiguous keyword result continues to semantic routing.

Sensitive paths are exact directory-prefix matches. The configured path or any descendant separated by `/` or `\\` matches, while sibling names such as `/private-copy` do not match `/private`. Windows drive and UNC paths are compared case-insensitively; POSIX-style paths are case-sensitive. The matcher normalizes separator style in both configuration and request content. If multiple routes match, the longest configured path wins; equal-length matches on different routes are treated as ambiguous.

Path checks scan all non-system messages in the client-supplied request, including ordinary text, tool-result content, and assistant tool-call names and JSON arguments. This is independent of `recentUserMessages` because exact path matching is deterministic and needed to avoid losing a sensitive historical tool request.

MCP server checks inspect assistant tool-call names. A configured server name matches `mcp__<server>__<tool>` or `<server>__<tool>` exactly and case-insensitively. Server names cannot contain `__` and cannot be assigned to multiple routes. A tool call produced by a model cannot be rerouted retroactively; when the client sends that call and its result in the next request, the MCP route is selected before the result is replayed to the next model and can become sticky.

```jsonc
{
  "name": "search-knowledge-base",
  "target": "custom:mlx-community/Qwen4-35B-A3B-4bit",
  "minKeywordMatches": 1,
  "maxEditDistance": 1,
  "paths": [
    "/home/user/Private",
    "C:\\Users\\user\\Private"
  ],
  "mcpServers": ["company-private"],
  "keywords": [
    { "phrase": "knowledge base", "maxEditDistance": 2 },
    { "phrase": "personal notes" },
    { "phrase": "saved documents", "maxEditDistance": 0 }
  ],
  "threshold": 0.72,
  "examples": [
    "Search my personal knowledge base",
    "Look up this topic in my local notes"
  ]
}
```

For semantic routing, the runtime builds one centroid from the route examples and compares it with an embedding of the latest user message plus one prior user turn by default. The highest-scoring route wins only when it clears its threshold and exceeds the next route by `minMatchMargin`; close ambiguity falls through.

Set `autoRouting.stickiness.contentRouting` to `true` to make every winning path, MCP, keyword, or semantic target sticky for the current conversation, regardless of the route's own `sticky` value. Per-route `sticky: true` remains supported for more selective policies. An established content target is checked before keyword or semantic route evaluation, so a later general message cannot move the session to a different provider/model. A newly observed sensitive path is checked first and can replace an earlier target with the configured path target.

Set `autoRouting.stickiness.contentRoutingMatchAllHistory` to `true` to evaluate all client-supplied messages when no cached content target is available. This is useful after a process restart or cache expiry. By default, only the configured recent user-message window is evaluated. Whole-history vector matching uses successive chunks capped by `contentRouting.input.maxCharacters`, so later history is not silently discarded.

Decision order is:

1. A sensitive path route match.
2. A configured MCP server match in assistant tool-call history.
3. A previously selected sticky content route.
4. A confident keyword route match.
5. A confident semantic content-route match.
6. Existing tier stickiness, then retry and turn-limit escalation.
7. RouteLLM complexity scoring.
8. The existing `fallbackTier`.
9. Shared provider and context-window finalization.

For content-only mode, misses go directly to `fallbackTier`. Embedding failures also use that fallback unless sticky content routing is enabled, in which case the proxy returns `content_routing_unavailable`. For combined mode, the same distinction applies before complexity routing. Content routes do not inherit low/middle/high semantics: they are exact targets and are never context-promoted. An exact target that cannot satisfy the context budget returns `context_length_exceeded`.

## Configuration UX

### Zero-file CLI mode

Users can configure a simple policy entirely with CLI arguments. No configuration file is created in this mode.

Supported options are:

```text
--auto-routing-complexity
--auto-routing-content
--auto-routing-virtual-model router
--auto-routing-complexity-low copilot:<model-id>
--auto-routing-complexity-middle copilot:<model-id>
--auto-routing-complexity-high copilot:<model-id>
--custom-provider-base-url <origin-or-v1-url>
--custom-provider-api-key <secret>
--custom-provider-bearer-token <secret>
--custom-provider-header KEY=VALUE
--auto-routing-init [FILE]
--auto-routing-complexity-threshold-low-middle <0..1>
--auto-routing-complexity-threshold-middle-high <0..1>
--auto-routing-fallback middle|high|low
--auto-routing-complexity-low-context-tokens <tokens>
--auto-routing-complexity-middle-context-tokens <tokens>
--auto-routing-complexity-high-context-tokens <tokens>
--auto-routing-context-overflow promote|error
--auto-routing-output-reserve-tokens <tokens>
--auto-routing-complexity-model-path <file>
--auto-routing-complexity-vocab-path <file>
--auto-routing-complexity-metadata-path <file>
--auto-routing-config <path>
--update-complexity-router-model
--update-content-router-model
```

Targets use an explicit provider-qualified form such as `copilot:<model-id>` or `custom:<model-id>`. This avoids guessing a provider from arbitrary model-name prefixes.

Use `--help` for the standard options used in normal startup, including `--auto-routing-init <FILE>`. When the optional path is omitted, `--auto-routing-init` writes `~/.copilot-proxy/auto-routing.jsonc`. Use `--help-advanced` for the full option catalog, including content/complexity enablement and tuning, model paths and updates, Copilot runtime controls, Azure Foundry controls, and log-level controls. Help renders option names with their `--` prefix and value placeholders describe the value type rather than repeating the option name.

Auto-routing uses `--custom-provider-base-url`, `--custom-provider-api-key`, `--custom-provider-bearer-token`, and `--custom-provider-header` for the `custom:` provider. With auto-routing enabled, these connection values configure direct custom-target dispatch and are not installed as a process-wide provider configuration on Copilot sessions. `COPILOT_PROXY_CUSTOM_BASE_URL`, `COPILOT_PROXY_CUSTOM_API_KEY`, and `COPILOT_PROXY_CUSTOM_BEARER_TOKEN` provide environment-backed equivalents. Outside auto-routing, the options configure every Copilot SDK session through the Custom Provider.

### Configuration file mode

`--auto-routing-config <path>` reads an explicit file. Without an explicit path, the proxy does not create a file merely because the application starts.

The executable creates `~/.copilot-proxy/auto-routing.jsonc` only when the user runs `--auto-routing-init` without a path, or writes to the supplied `.jsonc` path when one is provided. Routing config paths ending in `.json` are rejected. Service installation can persist the equivalent policy in its existing protected service configuration. Ordinary startup never creates the file. A creation notice is written to stderr and includes the absolute path and permissions.

`list-models` aggregates models from every configured provider. It includes the Copilot SDK catalog, the custom OpenAI-compatible `/v1/models` response, configured Azure Foundry deployments, enabled auto-routing targets, and the `router` virtual model. If a custom provider's catalog is unavailable, explicitly configured routing targets are still listed.

Global configuration options are recursive and can be placed before or after subcommands. Configuration-bearing options for logging, Copilot runtime/authentication, custom providers, Azure Foundry, TLS/server, and auto-routing work on either side of subcommands. Side-effecting initialization and update options remain root-only.

The model table uses dynamically computed column widths and exactly two spaces between columns, so it remains compact and aligned even for long model IDs.

Generated `.jsonc` files contain explanatory `//` comments and use restrictive permissions consistent with the existing service configuration store. The loader accepts comments and trailing commas. API keys should be supplied through environment-variable references where possible and must never be logged.

### Example: personal knowledge base with Splash

[docs/example-auto-routing.jsonc](example-auto-routing.jsonc) is a complete commented example for a local Splash OpenAI-compatible endpoint at `http://localhost:8000` without an API key. Personal knowledge-base searches use `mlx-community/Qwen4-35B-A3B-4bit` through that local endpoint; web/research requests that are outside the knowledge base use `gpt-6.3-astra`; other requests use Luna, Terra, or `claude-opus-5.5` according to complexity.

Copy the example to the default user config path:

```bash
mkdir -p ~/.copilot-proxy
cp docs/example-auto-routing.jsonc ~/.copilot-proxy/auto-routing.jsonc
```

Verify every configured and discovered provider model, including the Splash model:

```bash
CopilotProxy list-models --auto-routing-config ~/.copilot-proxy/auto-routing.jsonc
```

Install it as the per-user background service:

```bash
./install.sh --kill --auto-routing-config ~/.copilot-proxy/auto-routing.jsonc
```

`--kill` stops the existing process before rebuilding. The installer preserves
other saved service settings and replaces only the auto-routing policy. For the
standalone executable, the equivalent is:

```bash
CopilotProxy service install --auto-routing-config ~/.copilot-proxy/auto-routing.jsonc
```

The proxy accepts the root custom provider URL and automatically calls `http://localhost:8000/v1/chat/completions`. Specifying `http://localhost:8000/v1` is equivalent; appending the full `/v1/chat/completions` path is also accepted.

Run it directly as a local HTTP proxy without TLS or a proxy access key:

```bash
dotnet run --project CopilotProxy -- \
  --host 127.0.0.1 \
  --port 31415 \
  --auto-routing-config docs/example-auto-routing.jsonc
```

Call the proxy with the `router` virtual model. The configured semantic and complexity rules decide whether the request goes to the local Qwen model or one of the Copilot models:

```bash
curl http://127.0.0.1:31415/v1/chat/completions \
  -H 'content-type: application/json' \
  -d '{
    "model": "router",
    "messages": [
      {
        "role": "user",
        "content": "Search my personal knowledge base for notes about the project architecture."
      }
    ]
  }'
```

With this example, a personal knowledge-base query such as the one above selects the local `mlx-community/Qwen4-35B-A3B-4bit` route. Do not add `--https` or any custom-provider credential options for this example. The routing model downloads are enabled, while both `updateModel` flags remain `false` so startup does not force model updates.

Precedence, from highest to lowest, is:

1. Explicit CLI values and credential environment variables.
2. Explicit or generated auto-routing configuration.
3. Built-in defaults.

Auto-routing configuration uses three top-level sections. `autoRouting` contains common settings for the virtual model, providers, context, fallback, and stickiness. `complexityRouting` contains the complexity enable flag, router model, targets, thresholds, escalation, download, and update state. `contentRouting` contains the semantic model, input limits, routes, download, and update state. Within those sections, component-local names such as `targets`, `routerModel`, `download`, and `updateModel` are unambiguous.

Threshold defaults were calibrated against the quantized model using the representative simple and complex coding prompts. The low-to-middle threshold is `0.35`; the middle-to-high threshold is `0.40`. Model IDs remain entirely user-configurable and are validated against the selected provider at request time.

## Target Validation and Runtime Modes

At startup, target configuration is normalized into `(tier, provider, model)` records.

Validation rules:

- Complexity-only and combined modes require at least two distinct configured tiers when complexity is enabled.
- Content-only mode requires at least one content route and a resolvable `fallbackTier`; it does not require two tiers.
- Every content route requires a unique name, an exact `copilot:` or `custom:` target, and at least one non-empty path, one MCP server, at least two non-empty semantic examples, or at least one keyword.
- Configured paths must be non-empty and unique after separator normalization.
- MCP server names must be non-empty, cannot contain `__`, and must not be assigned to multiple routes.
- Keyword phrases must be unique per route. `maxEditDistance` values cannot be negative, and `minKeywordMatches` must be between 1 and the number of configured keywords.
- Routes may combine path, MCP, keyword, and semantic matching; path-only, MCP-only, and keyword-only routes skip semantic centroid preparation.
- Duplicate target models are allowed across tiers, but must not count as distinct complexity choices.
- An absent low or middle target is omitted from complexity routing. Threshold selection uses the configured tiers that exist.
- `fallbackTier` selects a configured middle target by default, otherwise high. It can be explicitly set to any configured tier.
- If no valid fallback target exists, content routing is disabled with a warning.
- A tier's `contextWindowTokens` is a total prompt-plus-output budget. If omitted, the proxy does not enforce a capacity assumption for that target.

### Context-window handling

The normalized request is token-estimated with the existing proxy tokenizer, including messages, system prompts, tools, schemas, per-message framing, and a conservative image allowance. The estimate receives a default 5% `tokenSafetyMarginPercent` because the exact tokenizer can vary by custom provider. The router reserves the explicit `max_tokens`/`max_completion_tokens` value, or at least `defaultOutputReserveTokens` when no output limit was supplied.

Context capacity is a hard constraint applied after difficulty, sticky, retry, turn-depth, or fallback selection. With the default `promote` behavior, a request that scores low but needs 300,000 tokens plus reserve cannot enter a 256k low model; it is promoted to the smallest configured higher tier that fits, such as an 800k middle model. Routing reason headers then use a `*-context-promotion` reason. If no configured higher tier can fit, or strict `error` behavior is selected, the proxy returns `context_length_exceeded` instead of truncating or switching to an unverified target.

The router does not silently compact or summarize conversation history because compression can remove tool results, constraints, citations, or subtle debugging state while hiding that mutation from the client. Clients can compact and resend history, use context-tier promotion, or select strict `error` mode and choose whether to summarize, reset, or switch models.

For the 1M/800k/256k example, the recommended default is therefore `high=1048576`, `middle=819200`, `low=262144`, `overflowBehavior=promote`. A 500k request cannot move from a previously selected high tier down to low because the retained history does not fit low; it can remain on high, or a fresh low-scoring request can be promoted to middle. Once the client explicitly compacts a conversation, the normal score may select low again. A tier's context value should represent the provider's effective input-plus-output limit, not a marketing-only maximum if the provider applies a smaller request limit.

Startup is provider-aware:

- **Local-only:** the Copilot SDK client is not started and no Copilot login is required.
- **Copilot-only:** the existing authenticated Copilot runtime starts normally.
- **Mixed:** the Copilot runtime starts lazily on the first Copilot-targeted request, while local requests can proceed without a Copilot login.

Existing non-auto-routing behavior starts Copilot normally; the lazy startup applies only to auto-routing with mixed providers.

## Complexity Router Model Asset

### Source and export

`scripts/export_complexity_router_model.py` provides a repeatable export from:

```text
routellm/bert_gpt4_augmented
```

The script:

1. Pin an explicit Hugging Face revision rather than depending on a moving `main` branch.
2. Install or validate `optimum[onnxruntime]` and `transformers` in a separate Python environment.
3. Export the `text-classification` model to ONNX.
4. Dynamically quantize it to INT8 with per-channel weights, selecting ARM64, AVX512/VNNI, or AVX2 support in a documented deterministic order.
5. Copy `tokenizer.json`, `sentencepiece.bpe.model`, `tokenizer_config.json`, `config.json`, and the model `LICENSE`.
6. Inspect the ONNX graph and write exact input and output tensor metadata.
7. Verify the model's three-class `id2label` map and encode RouteLLM's BERT score rule in metadata: `softmax(logits)[0]`. Classes 1 and 2 are the tie/strong-win classes combined by RouteLLM. The C# runtime uses the metadata index rather than guessing from label count.
8. Compare original and quantized scores for representative fixtures with a maximum allowed absolute delta of 0.03.
9. Generate `complexity-router-metadata.json` containing the source revision, tokenizer settings, model hashes, graph names, dimensions, label mapping, and quantization settings.
10. Run a final integrity check over every generated asset.

### Repository and release storage

The quantized ONNX model is tracked with Git LFS under `Models/ComplexityRouter/`. Tokenizer, configuration, and metadata files remain ordinary Git files where practical, and the repository's `.gitattributes` rules identify the ONNX binary for LFS.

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
complexity-router-metadata.json
SHA256SUMS
```

`SHA256SUMS` hashes every payload file. The application trusts only the configured Copilot Proxy GitHub repository and verifies the full set of hashes before atomically promoting files into the per-user cache.

Release CI checks out Git LFS content explicitly, verifies the generated bundle independently from the exporter, and packages the model separately from the existing single-file executable. The executable archives keep their current size profile; users who do not enable auto-routing never need the model bundle.

### Runtime asset resolution

When auto-routing is enabled, asset resolution proceeds in this order:

1. Explicit `--auto-routing-complexity-model-path`, vocab path, and metadata path.
2. The directory provided by `--auto-routing-config`, when relative paths are configured there.
3. `Models/ComplexityRouter/` beside the executable.
4. `~/.copilot-proxy/complexity-router/` on macOS/Linux or `%USERPROFILE%\.copilot-proxy\complexity-router\` on Windows.
5. If no complete, valid bundle exists and download is enabled, download the matching release bundle into a temporary directory, validate it, and atomically promote it to that per-user cache.

The executable never writes a downloaded model into its own installation directory. This matters on Windows where `Program Files` or a signed self-contained executable directory can be read-only to the service account. It first checks explicit paths, the executable-adjacent source/development bundle, and the per-user cache before contacting GitHub, so a valid cache is not downloaded again when the executable directory is absent or non-writable.

The executable reports the resolution source, bundle version, and destination. It never includes the approximately 279 MB model inside the managed single-file archive. Source builds may copy the LFS model bundle to `bin`, but publish explicitly excludes it.

If the model cannot be loaded and the configured fallback target remains available, startup continues in fallback-only mode. Otherwise auto-routing is disabled with a warning rather than producing a fatal configuration error.

### Updating

`--update-complexity-router-model` checks the Copilot Proxy GitHub release model manifest for the current supported router version, downloads only when the installed revision/hash differs, verifies all hashes, then atomically replaces the bundle.

Safeguards include an installation lock for concurrent processes, retention of the previous bundle until replacement succeeds, cancellation during download, HTTPS-only redirects to approved hosts, and a non-secret update summary. Update commands change only the model bundle; a failed update leaves a valid previous bundle in service.

## Content Router Model Asset

The content router uses `sentence-transformers/all-MiniLM-L6-v2`, pinned at revision `1110a243fdf4706b3f48f1d95db1a4f5529b4d41`. The export script is `scripts/export_content_router_model.py`; it exports ONNX, dynamically quantizes the transformer, verifies quantized/original cosine similarity, and writes the checksummed bundle under `Models/ContentRouter/`.

The runtime loads a BERT/WordPiece tokenizer from `vocab.txt`, runs the ONNX model with dynamic input tensor support, performs mean pooling with the attention mask, and L2-normalizes 384-dimensional vectors. Route prototypes are embedded once during lazy initialization. Query-to-prototype cosine similarity is entirely local.

The independent release asset is `CopilotProxy-Content-Router-Model.zip`, approximately 23 MB quantized. It contains the ONNX model, tokenizer/config files, `content-router-metadata.json`, `LICENSE`, and `SHA256SUMS`. Release CI verifies the same checksum manifest that the downloader uses before atomically promoting a cache installation.

Content asset resolution is:

1. Explicit `embeddingModel` model, tokenizer, and metadata paths.
2. Relative paths resolved against `--auto-routing-config` or the executable base directory.
3. `Models/ContentRouter/` beside the executable.
4. `~/.copilot-proxy/content-router/` on macOS/Linux or `%USERPROFILE%\.copilot-proxy\content-router\` on Windows.
5. Download to the independent per-user cache when enabled and no complete bundle is available.

Use `--update-content-router-model` to check and update this bundle independently. `--update-complexity-router-model` remains the RouteLLM complexity-model update command. A failed update retains a previously valid bundle, and an unavailable or corrupt content bundle falls through to complexity or `fallbackTier` without affecting normal process startup.

## In-Process ONNX Scorer

The singleton `ComplexityRouter` service uses `Microsoft.ML.OnnxRuntime` and the existing `Microsoft.ML.Tokenizers` dependency. It preserves the model-token counting behavior and disposes its tokenizer/session resources with the host. The RouteLLM checkpoint is identified as the `bert` router in upstream metadata; its actual pinned architecture is XLM-R.

Initialization parses and validates the selected router metadata, creates the tokenizer and ONNX session with bounded CPU threading, verifies tensor names, types, ranks, and dimensions, and detects optional `token_type_ids` inputs. The strong-label output index is validated from metadata.

Inference encodes the routing text with the XLM-R `SentencePieceTokenizer`, adds BOS/EOS exactly once, truncates to `MaxSequenceLength - 2`, builds the required `DenseTensor<long>` inputs, and runs on a bounded execution path. The verified three-class logits are converted to a stable softmax probability for the configured strong-label index, currently class 0. Router timing is returned separately from the score.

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

1. Evaluate sensitive path routes across client-supplied message and tool-call history.
2. Evaluate configured MCP server names in assistant tool-call history.
3. If a cached sticky content decision exists, retain its exact provider/model target.
4. Evaluate keyword and semantic content routes against the configured history scope.
5. If the request explicitly selects a sticky conversation ID and cached state is middle/high, retain that tier.
6. If assistant history carries valid proxy routing metadata for the high tier, use high.
7. If the latest user content contains a configured retry phrase, escalate directly to high.
8. If user-turn counts exceed tier-specific limits, escalate to at least middle or high according to policy.
9. Otherwise, score the constructed routing prompt and apply the configured thresholds.
10. If complexity scoring is unavailable or throws, select the configured fallback tier.

When fewer than three tiers are configured, thresholds are compacted without changing their semantic order. For example, low/high configurations use a single effective threshold. One-target configurations disable auto-routing with a warning.

A high, escalated, or sticky content target remains sticky for subsequent requests when enabled. Sticky state expires after a bounded TTL, is bounded by entry count, and is never persisted to disk. With `contentRoutingMatchAllHistory` enabled, an expired or evicted content decision can be reconstructed from the client-supplied history.

## Sticky Conversation Identity

Sticky routing uses the following identity sources, in descending priority:

1. `X-Copilot-Proxy-Conversation-Id` request header.
2. A configured OpenAI/Anthropic metadata field echoed by the client.
3. A sequence of SHA-256 fingerprints over the client-supplied user-message history.

Do not place conversation content or hashes derived from sensitive content in logs. A client-provided ID is treated as an opaque cache key and is length-limited.

Sticky routing is a convenience and escalation safeguard, not a server-side conversation authority. Full conversation history still comes from the client on each request. Resend the full history and use a stable conversation ID for the strongest available sticky behavior.

## Provider Dispatch

Resolved targets flow through the shared dispatcher:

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
- Configured credentials and headers are added only to the upstream request.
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
- `X-Proxy-Complexity-Score`
- `X-Proxy-Content-Route`
- `X-Proxy-Content-Similarity`
- `X-Proxy-Content-Latency-Ms` on semantic matches
- `X-Proxy-Keyword-Score`
- `X-Proxy-Keyword-Matches`
- `X-Proxy-Keyword-Edit-Distance`
- `X-Proxy-Router-Latency-Ms`

A path, MCP, keyword, or semantic decision reports tier `content`. The reason is a bounded value such as `path:<route>`, `mcp:<route>`, `keyword:<route>`, `content-vector:<route>`, `sticky-content`, `score`, `retry-keyword`, `turn-limit`, `sticky`, or `fallback`.

Information-level routing logs include provider, tier, model, score when available, reason, and latency. Prompt text, credentials, complete conversation hashes, and upstream secrets are excluded. CORS exposes the new routing headers.

`/health` reports whether auto-routing is enabled, its virtual model, and whether its policy uses Copilot, but never reveals credentials or full endpoint configuration. `GET /v1/models` includes `router` when active and may independently include Copilot's catalog-provided `auto` model.

## Compatibility Contract

- Auto-routing remains disabled unless explicitly enabled.
- `model: "auto"` is reserved for the Copilot SDK's native cloud-model router and bypasses the proxy resolver.
- `model: "router"` is the proxy-owned virtual model and is the only OpenAI/Anthropic request model intercepted by the proxy resolver.
- Existing requests with other concrete model names bypass the resolver.
- Existing global Custom Provider, Azure Foundry, GHES, and Copilot-only modes retain current behavior.
- Azure Foundry remains a separate passthrough provider unless it is later generalized into a named provider.
- A request for `model: "router"` while routing is disabled returns the same model-not-found error class as another unavailable virtual model.
- A request for `model: "auto"` is resolved only through the normal Copilot model catalog and retains Copilot's native cloud-only auto routing semantics.

## Validation and Benchmarks

### Unit coverage

- Low, middle, and high threshold boundaries.
- Missing low or middle tiers.
- One-target disablement with warning/no exception.
- Fallback default and explicit fallback selection.
- Retry keywords with case-insensitive matching.
- User-turn escalation by configured tier.
- Sticky routing from header, metadata, and history fingerprint.
- Cross-platform POSIX, drive-letter, and UNC path matching with directory-prefix boundaries.
- MCP server extraction from `mcp__<server>__<tool>` and `<server>__<tool>` names, including ambiguity rejection.
- Sensitive paths in message content and JSON assistant tool-call arguments.
- A new sensitive path or MCP signal overriding an earlier sticky content target, then retaining the safe target.
- Sticky expiry and entry-count eviction.
- Tokenization with `[CLS]`/`[SEP]`, truncation, attention masks, and optional token types.
- Stable softmax and verified strong-label index selection.
- Scorer initialization failure and inference failure fallback.
- Rewriting only the JSON `model` property.
- Secret redaction and header forwarding policy.

### Integration coverage with fake providers

- A simple email-regex prompt selects low through a fake scorer.
- A lock-free ring-buffer prompt selects high through a fake scorer.
- Retry text and turn depth escalate without invoking the scorer.
- A subsequent request remains sticky on the escalated tier.
- Copilot target requests reach the fake `ICopilotBackend` with the resolved model.
- OpenAI target requests reach a local fake upstream and preserve streaming.
- OpenAI, Responses, legacy Completions, and Anthropic requests receive routing headers for `router` requests.
- An OpenAI assistant tool-call path selects a configured safe model and remains sticky across the next request.
- An MCP tool call and its result select the configured safe model before the result is replayed upstream.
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

The test does not require each fixture to cross the production `0.35`/`0.40` absolute boundaries on every CPU architecture. ONNX Runtime quantization and vector kernels can shift score magnitudes between runtimes. Instead, it requires the complex fixture to score above the simple fixture, then derives thresholds between the two measured fixture scores to validate low/high resolver integration end to end.

### Performance benchmark

Run the checked-in real-model benchmark from the repository root:

```bash
scripts/benchmark-auto-routing.sh --iterations 50 --warmup 10 --cold-runs 3
```

The benchmark uses the production `AutoModelResolver`, both checked-in ONNX bundles, and a representative policy with a three-tier complexity target and one semantic knowledge-base route. It compares:

- No auto-routing: concrete-model bypass.
- Complexity-only: a RouteLLM score for every request.
- Content-only: semantic hits and fallback misses.
- Both: semantic hits plus content misses that continue into complexity routing.

The generated report is written to `benchmarks/auto-routing-performance-report.md`. It includes median process-local cold initialization, warm mean/p50/p95/max latency, throughput, added delay versus the no-routing baseline, managed allocations, route reasons, and per-request path latency. It excludes HTTP, upstream provider/network, and generation time so the numbers isolate routing overhead. Cold measurements do not flush the operating-system file cache and should be compared on the same machine.

### Packaging and download coverage

- A normal repository checkout without enabled auto-routing has no download side effect.
- LFS pointer files are rejected as model assets.
- A corrupt download is deleted and the previous bundle remains active.
- A checksum mismatch cannot be promoted.
- Concurrent `--update-complexity-router-model` operations use one installation lock.
- RID-specific single-file publishes start with auto-routing disabled.
- A published executable can download, verify, and use a router bundle with no Python or .NET SDK installed.
- `--update-complexity-router-model` is idempotent and reports when no download is needed.

## Defaults

- Proxy virtual model: `router`
- Copilot-native virtual model: `auto`, passed through without proxy routing
- Targets: `copilot:<model>` or `custom:<model>`
- Custom OpenAI-compatible providers: one existing Custom Provider connection reused by all `custom:` tiers
- Default thresholds: `0.35` low-to-middle and `0.40` middle-to-high
- Fallback: configured middle, otherwise high, unless explicitly overridden
- Retry escalation: directly to high
- Sticky state: enabled, one-hour TTL, maximum 1,024 entries
- Sticky content routing: disabled by default
- Whole-history recovery for sticky content: disabled by default; uses the configured recent user-message window otherwise
- `--update-complexity-router-model`: checks the current GitHub release bundle, installs only when needed, then starts the server
- Model artifacts: Git LFS in the repository and separate `CopilotProxy-Complexity-Router-Model.zip` and `CopilotProxy-Content-Router-Model.zip` release assets

## Runtime Validation

The test suite covers real ONNX Runtime and SentencePiece inference, relative ranking across ONNX runs, all four generation endpoints, Copilot `auto` bypass behavior, sticky and escalation paths, context enforcement, custom-provider dispatch, checksum and bundle integrity, cache reuse, and single-file publishing without embedded model assets. Run `dotnet test copilot-proxy.sln -c Release` for the complete contract and integration suite.
