# Copilot Proxy

## Purpose

- .NET 11, self-contained local proxy that exposes OpenAI- and Anthropic-compatible APIs over Microsoft Copilot SDK sessions or configured OpenAI-compatible providers.
- Requests are stateless: one short-lived Copilot session and one model call per request. The client owns conversation history; the proxy must not add durable conversation state.
- The optional `router` virtual model can combine local ONNX content and complexity routing. Copilot SDK `model: "auto"` is separate and must remain cloud-only passthrough behavior.
- This is a single-user local service, not a multi-tenant gateway. Preserve isolated sessions, protected credentials, tool non-execution, and loopback-first defaults.

## Repository Map

- `CopilotProxy/Cli/`: command definitions, option binding, login, and service management.
- `CopilotProxy/Endpoints/`: protocol adapters for OpenAI Chat/Completions/Responses and Anthropic Messages.
- `CopilotProxy/Hosting/`: DI, middleware, TLS, host startup, and provider dispatch wiring.
- `CopilotProxy/Models/`: external protocol DTOs.
- `CopilotProxy/Services/`: protocol-neutral contracts, Copilot sessions, provider backends, routing, token/SSE mapping, and cleanup.
- `CopilotProxy.Tests/`: contract, integration, platform-service, and real-model routing tests.
- `Models/ComplexityRouter/` and `Models/ContentRouter/`: separate Git LFS ONNX bundles; source builds copy them, single-file publishes must not include them.
- `scripts/`, `docs/`, and `.github/workflows/`: maintenance, generated documentation, model verification, publishing, and CI/release automation.

## Invariants

- Add protocol behavior at the shared request/result boundary when possible; do not duplicate fixes independently across endpoint adapters.
- Keep model/provider dispatch explicit. Do not infer a provider from a model name or mutate process-wide Copilot configuration per request.
- Client tools are declarations/handoffs only; the proxy never executes them.
- Preserve streaming, usage, tool-call, reasoning, and error-envelope compatibility when changing mappings.
- Auto-routing order is content match, stickiness, escalation, complexity, fallback, then common context/provider finalization. Exact content targets are not tier-promoted.
- Treat `autoRouting`, `complexityRouting`, and `contentRouting` as the only config sections. Common settings belong in `autoRouting`; unknown or obsolete properties are rejected by `AutoRoutingConfiguration`.
- Do not silently replace or weaken model checksums, Git LFS verification, cache atomicity, redirect restrictions, or model metadata validation.

## Workflows

- Build: `dotnet build copilot-proxy.sln -c Release --nologo`
- Test: `dotnet test copilot-proxy.sln -c Release --nologo`
- Local run: `dotnet run --project CopilotProxy -- --host 127.0.0.1 --port 31415`
- CI mirrors `scripts/verify-auto-routing-models.sh`, then restore/build/test. Git LFS must be hydrated before real-model tests.
- Run `pwsh -NoProfile -File scripts/update-cli-help-overview.ps1` whenever any CLI command, option, placeholder, description, or standard/advanced visibility changes. `docs/CLI-Help-Overview.md` is generated; never edit it directly.
- Use `scripts/benchmark-auto-routing.sh` for reproducible no-routing/complexity/content/combined latency measurements. Do not replace real-model benchmark behavior with fake timings.
- Before editing, check the worktree and preserve unrelated user changes. Use focused tests first, then the full solution suite.
