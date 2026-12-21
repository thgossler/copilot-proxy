<div align="center">

[![Issues][issues-shield]][issues-url] [![Forks][forks-shield]][forks-url]
[![Stargazers][stars-shield]][stars-url] [![MIT
License][license-shield]][license-url]

</div>

<br />
<div align="center">
  <a href="https://github.com/thgossler/copilot-proxy">
    <img src="images/copilot-proxy-logo.png" alt="Logo" width="96" height="96">
  </a>

  <h1 align="center">Copilot Proxy</h1>

  <p align="center">
    A local API proxy that connects<br/> 
    OpenAI- and Anthropic-compatible clients to<br/> 
    GitHub Copilot and custom model providers.<br/> 
    Optional auto-routing selects cloud or local models<br/> 
    based on request content and complexity.<br/>
    <br/>
    <a href="https://github.com/thgossler/copilot-proxy/issues">Report Bug</a>
    ·
    <a href="https://github.com/thgossler/copilot-proxy/issues">Request Feature</a>
    ·
    <a href="docs/configuration.md">Documentation</a>
    ·
    <a href="#contributing">Contribute</a>
    ·
    <a href="#sponsor">Sponsor project</a>
  </p>
</div>

## Introduction

Copilot Proxy is a modern, pure .NET 11, self-contained local server for OpenAI-
and Anthropic-compatible clients. It keeps the core surface small, while
including the operational essentials needed to use it: protected credentials,
direct TLS, background installation, protocol translation, streaming, tools,
model discovery, and Custom Provider endpoints.

It can translate requests into Microsoft Copilot SDK sessions or send them to a
custom OpenAI-compatible endpoint. Optional `router` mode adds sensitive-path,
MCP server, keyword, semantic, and complexity-based selection across cloud and
local models without moving routing prompts or conversation history to another
service. Path routes can recognize Windows, UNC, and POSIX filesystem paths in
request content and tool-call history, while MCP routes recognize configured
servers from model tool-call names. Keyword routes use optional Levenshtein
matching with per-keyword edit-distance limits for reliable typo-tolerant
selection.

Its differentiator is the combination of the official SDK runtime, isolated
per-request sessions, optional in-process path, MCP server, keyword, semantic,
and complexity routing across Copilot and Custom Provider models, GitHub
Enterprise Cloud data-residency routing, direct TLS, optional client
authentication, and per-user OS background-service operation.

Example uses include local tools that don't support access key or provider
subscriptions, agents in containers that don't have Internet but only local
network access, access Anthropic models from only OpenAI-compatible tools and
SDKs, access other models from only Anthropic-compatible clients, etc.

The proxy is stateless, loopback-first, and does not execute client tools. Proxy
sessions use a private Copilot data directory so they do not appear in the
regular GitHub Copilot CLI or VS Code chat history.

### Stateless by design

Every API request runs in its own short-lived Copilot SDK session. The proxy
imports the client's conversation as native session history, makes exactly one
model call, and then deletes the session. This has several advantages:

- **The client owns the conversation.** Context compaction, edited or retried
  history, branching, and switching models or tools between requests just work,
  because nothing on the server can drift out of sync.
- **No conversation content is retained.** Conversation content does not outlive
  the request, which keeps the privacy and cleanup guarantees simple and
  verifiable. The optional `router` may keep a bounded, expiring in-memory cache
  of tier choices keyed by an explicit conversation ID or history fingerprint;
  this cache contains routing metadata, not conversation history.
- **Requests are isolated.** Concurrent requests, parallel agents, and
  sub-agents cannot interfere with each other. There is no inference-session
  affinity; when enabled, router sticky mode may intentionally preserve only the
  selected model tier for a conversation.
- **Restarts are safe.** After a proxy or runtime restart, an expired login, or
  a disconnected client, there is no long-lived session state to recover or
  reconcile; the next request simply starts fresh.
- **Native quality without state.** Prior turns, tool calls, tool results, and
  images are replayed as real conversation history, not as a flattened
  transcript, and provider prompt caching still applies across requests.

The trade-off is a small local overhead per request for creating the session and
importing the history.

## Features

- Official Microsoft Copilot SDK v2 runtime, with no reverse-engineered Copilot
  HTTP endpoint dependency
- OpenAI-compatible Chat Completions, legacy Completions, Responses API, model
  listing, embeddings, and streaming
- Anthropic-compatible Messages API, thinking blocks, tool use, token counting,
  streaming, and Claude Code server-side auto-mode safeguards
- Vision inputs, system prompts, reasoning effort, usage information, response
  schemas, native output limits, and stop sequences
- Native multi-turn replay: client conversations, tool requests, and tool
  results are imported as Copilot session history, and the client's system
  prompt replaces Copilot's agent prompt
- External client-tool handoff: tool declarations are exposed to the model, but
  the proxy never executes client-owned tools
- GitHub.com and GitHub Enterprise Cloud authentication, including custom
  `*.ghe.com` data-residency hosts
- Native GitHub Enterprise Server 3.22.3+ offline/provider mode, including
  appliance-hosted model providers and private PAT authentication
- Isolated proxy login and request state so proxy sessions do not appear in the
  normal Copilot CLI or VS Code history
- Per-user background installation for Linux systemd, macOS launchd, and Windows
  Task Scheduler, with automatic restart and proactive re-authentication prompts
- Optional bearer/`x-api-key` authentication, direct PFX/PEM TLS, developer
  certificate trust, and warnings for unsafe network binds
- Custom Provider configuration and optional Azure AI Foundry passthrough
- Optional in-process `router` model with cross-platform sensitive-path and MCP
  server matching, deterministic keyword/Levenshtein matching, local ONNX
  semantic matching, and practical three-tier complexity routing across
  Copilot-only, local-only OpenAI-compatible, and mixed cloud/local models.
  Optional sticky content routing avoids later requests moving sensitive history
  to an unwanted provider. Copilot SDK `model: "auto"` remains a separate
  cloud-only option; `router` is the proxy feature that can also use local
  providers. See [Local Auto-Routing](docs/auto-routing.md)
- .NET 11, self-contained publishing, and validated Windows, macOS, and Linux
  binaries for x64 and ARM64
- Production-style safeguards for a single-user local service: protocol error
  envelopes, protected service configuration, cleanup that fails closed, bounded
  request handling, and broad contract/integration coverage

This is not a multi-tenant SaaS gateway. It does not provide per-user billing,
quota administration, distributed state, high availability, or centralized
auditing. Use a reverse proxy and an organizational gateway when those controls
are required.

See [API Compatibility](docs/api-compatibility.md) for endpoint and streaming
details.

## Requirements

- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) for source
  builds; released self-contained binaries do not need an installed SDK
- [GitHub Copilot CLI](https://github.com/github/copilot-cli) when using Copilot
  targets or existing non-local modes; local-only `router` mode does not require
  it
- A GitHub Copilot subscription for GitHub.com/GHE.com, or a GHES 3.22.3+
  instance with an administrator-configured Copilot model provider for Copilot
  targets. Local-only `router` configurations do not require a Copilot login;
  mixed configurations require it only when a Copilot tier is selected

The examples use shell-neutral `dotnet` commands. On Windows, use PowerShell or
Command Prompt; the same `dotnet run`, login, and list-models syntax works in
all three. For environment variables, use the platform-specific examples below.

The `copilot` executable must be on `PATH`, or pass `--copilot-cli-path <path>`
to point to it. Windows `.exe`, `.cmd`, and `.bat` command shims are supported.

## Quick Start From a Downloaded Release

Download the archive for your operating system and architecture from the [GitHub
Releases](https://github.com/thgossler/copilot-proxy/releases) page. Windows
releases use ZIP archives; macOS and Linux releases use `.tar.gz` archives. The
commands below use a ZIP example and also show the Unix archive alternative.

```bash
# Extract the downloaded Windows ZIP into a dedicated directory.
mkdir CopilotProxy-release
unzip copilot-proxy-VERSION-RID.zip -d CopilotProxy-release

# For macOS/Linux, use the matching command instead of unzip:
# tar -xzf copilot-proxy-VERSION-RID.tar.gz -C CopilotProxy-release

cd CopilotProxy-release

# Select the extracted executable for your platform.
PROXY=./CopilotProxy
# Windows with Git Bash: PROXY=./CopilotProxy.exe
chmod +x "$PROXY"

# Authenticate GitHub.com in the proxy's isolated Copilot home.
"$PROXY" login

# For a GitHub Enterprise Cloud data-residency host, use this instead of login above:
# "$PROXY" --copilot-github-host https://example.ghe.com login

# GitHub Enterprise Server uses its configured offline provider instead of copilot login.
# When using GHES, skip the login commands above and set these before continuing:
# export COPILOT_PROVIDER_GHES_HOST=https://ghes.example.com
# export COPILOT_PROVIDER_GHES_TOKEN="$(gh auth token --hostname ghes.example.com)"

# Confirm the models available to the authenticated/default provider.
"$PROXY" list-models

# Start the proxy manually, then stop it with Ctrl+C before installing the service.
"$PROXY" --host 127.0.0.1 --port 31415

# Install the same configuration as a per-user background service.
"$PROXY" --host 127.0.0.1 --port 31415 service install
```

The release executable is self-contained and does not require the .NET SDK. Use
`login --device-code` for headless authentication, and use `service status`,
`service restart`, or `service uninstall` to manage an installed background
service. Add `--https` to the manual or install command when TLS is required.

## Quick Start From a Source Checkout

Clone and build the project:

```bash
git clone https://github.com/thgossler/copilot-proxy.git
cd copilot-proxy
dotnet build copilot-proxy.sln -c Release
```

Authenticate the proxy into its isolated Copilot home:

```text
dotnet run --project CopilotProxy -- login
```

Use `login --device-code` for headless/remote machines, `login --web-flow` to
force browser authentication, or `login --with-token` to read a token from
standard input. Add `login --force` to any mode to select the authentication
provider and GitHub account again. Forced browser and device-code flows request
GitHub's account picker instead of silently reusing the browser's existing
GitHub session, and ambient `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, `GITHUB_TOKEN`,
and `GITHUB_ASKPASS` values are ignored for that login attempt.

For GitHub Enterprise Cloud with data residency:

```bash
dotnet run --project CopilotProxy -- --copilot-github-host https://example.ghe.com login
```

A Business/Enterprise Copilot plan on `github.com` uses the normal GitHub host.
`--copilot-github-host` is specifically for an Enterprise Cloud data-residency
tenant such as `example.ghe.com`.

For GitHub Enterprise Server 3.22.3 or later, the appliance administrator must
first configure a Copilot model provider. Then configure the proxy with the GHES
hostname and a GHES personal access token. Environment variables are preferred
for unattended use:

```bash
export COPILOT_PROVIDER_GHES_HOST=https://ghes.example.com
export COPILOT_PROVIDER_GHES_TOKEN="$(gh auth token --hostname ghes.example.com)"
dotnet run --project CopilotProxy -- list-models
```

GHES provider mode deliberately enables `COPILOT_OFFLINE=true`. It does not use
`copilot login`, GitHub cloud model selection, cloud telemetry, or OAuth token
refresh; rotate the static GHES token and restart the proxy when needed.

Start the server:

```bash
dotnet run --project CopilotProxy -- --host 127.0.0.1 --port 31415
```

The repository root also provides convenience launchers. They build Release and
start HTTP by default; add `--debug` for a Debug build or `--https` for HTTPS:

```bash
./run.sh [--debug] [--https] [--kill] [--force-login] # macOS or Linux
run.cmd [--debug] [--https] [--kill] [--force-login]  # Windows
```

`--force-login` runs `login --force` with the newly rebuilt binary before the
proxy is started. It also works through `install.sh`/`install.cmd`,
authenticating before the background service is installed. A failed or cancelled
login aborts the launch and leaves the service unstarted.

### Path, MCP, keyword, and semantic auto-routing

The proxy-owned `router` virtual model can select an exact provider/model target
before running the semantic or complexity classifiers. This is useful for
reliable intents such as personal knowledge-base searches, local documents, or
specialized agents. Keyword routes support case-insensitive normalization,
stemming, multiword phrases, Levenshtein typo matching, a minimum match count,
and a per-keyword `maxEditDistance` override.

```jsonc
{
  "name": "search-knowledge-base",
  "target": "custom:mlx-community/Qwen4-35B-A3B-4bit",
  "minKeywordMatches": 1,
  "maxEditDistance": 1,
  "paths": [
    "/home/user/Notes/Personal",
    "C:\\Users\\user\\Obsidian\\KnowledgeBase",
    "\\\\server\\Sensitive"
  ],
  "mcpServers": [
    "company-private", 
    "mailbox-access"
  ],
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

A route can also list sensitive `paths` and `mcpServers`. Path matching treats
`/` and `\\` as separators, matches the configured directory or a descendant
without accepting sibling prefixes, and compares Windows drive/UNC paths
case-insensitively. POSIX paths remain case-sensitive. Path matching scans
client-supplied message text, tool results, and assistant tool-call arguments.

MCP server matching is exact and case-insensitive for assistant tool calls named
`mcp__<server>__<tool>` or `<server>__<tool>`. The server must be assigned to
only one route. When the client sends the model's tool call and its result in
the next request, the safe route is selected before that result is replayed to
the model. The proxy cannot retroactively change the model that originally
emitted the call.

For best-effort information-leak prevention, set
`autoRouting.stickiness.contentRouting` to keep the conversation on the exact
provider/model selected by a path, MCP server, keyword, or semantic route. This
can avoid sending later history from a local model to a public cloud model, or
from an external custom provider to company Copilot models. Set
`autoRouting.stickiness.contentRoutingMatchAllHistory` to re-evaluate the full
client-supplied history in bounded chunks after sticky state expires or is
unavailable. These settings are routing safeguards, not a confidentiality
boundary; classifier misses, omitted client history, or cache expiry can limit
protection.

Sensitive path and MCP routes run first. If they miss, keyword routes run,
followed by semantic embedding, tier stickiness, escalation, complexity, and the
configured fallback. Responses expose non-sensitive routing headers such as
`X-Proxy-Route-Reason`, `X-Proxy-Keyword-Matches`, and
`X-Proxy-Keyword-Edit-Distance`. See
[docs/example-auto-routing.jsonc](docs/example-auto-routing.jsonc) and the
[Local Auto-Routing guide](docs/auto-routing.md).

Before building, a run script checks for an existing Copilot Proxy process. When
one is found, it asks whether to stop it so the newly built binary can start;
`--kill` answers yes automatically. Non-interactive invocations fail safely and
tell the caller to rerun with `--kill`. The VS Code `build: Release` and `test:
All` tasks perform the same stop automatically on Windows, avoiding locked
Release binaries.

A rebuild does not replace the code loaded by an already-running proxy process.
On Windows it may also fail while an executable is locked by the running
process. Use the restart scripts after source changes:

```bash
./restart.sh                         # macOS or Linux
restart.cmd                          # Windows
```

With no options, they detect an installed background service and reuse its
protected service configuration. Otherwise they recover `--debug` and `--https`
from the running foreground process or the last `run` invocation. Explicit
`--debug` and/or `--https` override that selection and are applied when the
rebuilt process starts. The scripts stop matching Copilot Proxy processes before
building, then start a fresh process from the new output. For an installed
service, the operating-system service entry is restarted with its saved options.

The background installers use the same options:

```bash
./install.sh [--debug] [--https] [--kill] [--force-login] [--auto-routing-config FILE] # macOS or Linux
install.cmd [--debug] [--https] [--kill] [--force-login]  # Windows
```

On macOS/Linux, reinstalling preserves the protected service configuration when
no replacement options are supplied. Pass `--auto-routing-config FILE` to
replace only the saved auto-routing policy. The `--kill` option only stops the
current process before rebuilding; it does not reset service settings.

Remove the installed service definition and stop its OS-managed process with:

```bash
./install.sh --remove                 # macOS or Linux
install.cmd --remove                  # Windows
```

`--remove` must be used by itself. It does not rebuild or reinstall the proxy.

List the models available through the logged-in Copilot subscription:

```bash
dotnet run --project CopilotProxy -- list-models
```

## Background Service

Install Copilot Proxy as a per-user background task after authentication. Use
the built self-contained executable so the service continues to work if the
source checkout moves or is deleted:

```text
./CopilotProxy --host 127.0.0.1 --port 31415 service install
```

Supported supervisors are selected automatically:

- Windows: per-user Task Scheduler login task with restart-on-failure
- macOS: per-user LaunchAgent with `RunAtLoad` and `KeepAlive`
- Linux: per-user systemd unit with `Restart=always`

No service installation uses administrator privileges. On headless Linux, run
`loginctl enable-linger "$(whoami)"` once if the service must start before the
user logs in. Installation stores server options, including any configured
secrets, in the per-user `~/.copilot-proxy/service/service-options.json` file.
It is written with `0600` permissions on macOS/Linux and uses the normal private
user-profile ACL on Windows. Secrets are not placed in systemd, launchd, Task
Scheduler arguments, or generated scripts.

```text
CopilotProxy service status
CopilotProxy service stop
CopilotProxy service start
CopilotProxy service restart
CopilotProxy service uninstall
```

For GitHub.com and GHE.com, the installed service checks Copilot authentication
every five minutes. The Copilot SDK/runtime handles normal token refresh
silently. When refresh is no longer possible, the proxy opens a current-user
terminal with a re-authentication explanation and runs the isolated login flow.
After a successful login, it restarts the service. On headless Linux without a
terminal emulator, the service log contains the equivalent `service reauth`
command instead. Run that command manually to refresh authentication at any
time. GHES mode probes the configured provider during startup and every five
minutes, but never opens an OAuth login terminal. If the PAT is expired or
revoked, the probe fails and the service log requests token rotation; update
`COPILOT_PROVIDER_GHES_TOKEN` in the protected service configuration and restart
the service.

Keep the default loopback bind address for local-only use. To expose the proxy
on a machine or public IP address, configure a strong access key through the
environment so it is not written to shell history or exposed in the process
list:

```bash
export COPILOT_PROXY_ACCESS_KEY="$(openssl rand -hex 32)"
dotnet run --project CopilotProxy -- --host 0.0.0.0 --port 31415 --https \
  --tls-certificate-path ./server.pfx
```

Windows PowerShell:

```powershell
$env:COPILOT_PROXY_ACCESS_KEY = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
dotnet run --project CopilotProxy -- --host 0.0.0.0 --port 31415 --https `
  --tls-certificate-path .\server.pfx
```

A protected PFX or PEM key prompts for its password without echoing it. Use
`COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD` for unattended startup;
`--tls-certificate-password` is available but can leak through shell history or
process listings. The proxy never forwards either access-key or certificate
password values upstream.

`--https` uses a valid ASP.NET Core HTTPS development certificate from the
current-user store when one is available. If none exists, Copilot Proxy
generates and persists a proxy-owned self-signed certificate. This encrypts the
connection, but a self-signed certificate is not accepted by clients as a
trusted chain by default. Browsers and strict API clients can therefore display
a certificate warning or reject the connection.

For convenient local HTTPS, explicitly enable the standard trusted
development-certificate flow with the `localhost` host:

```bash
dotnet run --project CopilotProxy -- --host localhost --https --tls-trust-dev-certificate
```

`--tls-trust-dev-certificate` runs `dotnet dev-certs https --trust`, creating
the standard .NET development certificate when needed and asking the operating
system to trust it. This can display a one-time security prompt and requires the
.NET SDK. It is opt-in because changing the OS trust store is a
security-sensitive action; `--https` alone never makes that change.
`--tls-trust-dev-certificate` requires `--host localhost` so it selects the
certificate identity supported across .NET developer-certificate versions. For a
generated proxy certificate with a specific machine name or IP, use
generated-certificate mode with matching subject alternative names:

```bash
dotnet run --project CopilotProxy -- --host 0.0.0.0 --https \
  --tls-certificate-san proxy.example.com \
  --tls-certificate-san 192.168.1.20
```

For production or public access, use a certificate issued by a trusted CA for
the exact client-facing DNS name or IP; `--tls-trust-dev-certificate` and the
proxy-generated certificate are development conveniences, not public certificate
deployment. Direct HTTPS replaces the plain HTTP listener. A reverse proxy with
TLS is also supported. Non-loopback bindings produce warnings when TLS or an
access key is missing; restrict the listener and firewall to the clients that
need access.

## Client Setup

### OpenAI-compatible clients

Use these values in client applications:

```text
Base URL: http://127.0.0.1:31415/v1 (or https://... when TLS is enabled)
API key:  local (or the configured COPILOT_PROXY_ACCESS_KEY)
Model:    an ID returned by list-models
```

When access-key protection is enabled, clients must send the key as either
`Authorization: Bearer <key>` or `x-api-key: <key>`. The OpenAI SDK's API key
setting sends the bearer header. Anthropic clients normally send `x-api-key`.
Rotate the key by changing `COPILOT_PROXY_ACCESS_KEY` and restarting the proxy.

Environment variables (macOS/Linux shells):

```bash
export OPENAI_BASE_URL=http://127.0.0.1:31415/v1
export OPENAI_API_KEY=local
```

Environment variables (Windows PowerShell):

```powershell
$env:OPENAI_BASE_URL = "http://127.0.0.1:31415/v1"
$env:OPENAI_API_KEY = "local"
```

Use `/v1/chat/completions` for conventional clients and `/v1/responses` for
agents that use the Responses API.

### Anthropic-compatible clients

macOS/Linux:

```bash
export ANTHROPIC_BASE_URL=http://127.0.0.1:31415
export ANTHROPIC_API_KEY=local
```

Windows PowerShell:

```powershell
$env:ANTHROPIC_BASE_URL = "http://127.0.0.1:31415"
$env:ANTHROPIC_API_KEY = "local"
```

Claude Code and other Anthropic clients can use `/v1/messages` through the same
local server. For a ready-to-use isolated setup, run
`scripts/clients/claude-code-cli.sh <model>`. Claude Code v2.1.345 or later can
use server-side auto mode through Copilot Proxy: safeguard-bearing requests are
reviewed by Copilot's assisted-permission classifier, and matching
`safeguard_results` are returned before client tool execution. Missing or
unusable verdicts fail closed. This removes the separate billed fallback
classifier request used by otherwise ineligible gateway sessions.

## Examples

### OpenAI chat completion

```bash
curl http://127.0.0.1:31415/v1/chat/completions \
  -H "Content-Type: application/json" \
  -d '{
    "model": "<model-id>",
    "messages": [
      {"role": "system", "content": "Be concise."},
      {"role": "user", "content": "Explain this project in one sentence."}
    ],
    "reasoning_effort": "low",
    "max_completion_tokens": 100
  }'
```

Windows PowerShell equivalent:

```powershell
$body = @{
  model = "<model-id>"
  messages = @(
    @{ role = "system"; content = "Be concise." }
    @{ role = "user"; content = "Explain this project in one sentence." }
  )
  reasoning_effort = "low"
  max_completion_tokens = 100
} | ConvertTo-Json -Depth 6

Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:31415/v1/chat/completions" -ContentType "application/json" -Body $body
```

### Anthropic Messages

```bash
curl http://127.0.0.1:31415/v1/messages \
  -H "Content-Type: application/json" \
  -H "x-api-key: local" \
  -H "anthropic-version: 2023-06-01" \
  -d '{
    "model": "<model-id>",
    "max_tokens": 256,
    "thinking": {"type": "enabled", "budget_tokens": 128},
    "messages": [{"role": "user", "content": "Hello"}]
  }'
```

## Authentication and Session Isolation

The proxy uses a separate `COPILOT_HOME`: `~/.copilot-proxy/copilot` on
macOS/Linux and `%USERPROFILE%\.copilot-proxy\copilot` on Windows. Its login
configuration, cache, logs, and request sessions are isolated from the normal
Copilot CLI/VS Code state, so proxy chats do not appear in their history.
Copilot Proxy also expands explicit `~`, `~/`, or `~\` path arguments itself;
this is independent of the shell, since native `cmd.exe` does not expand tilde
paths. On Windows, prefer `$HOME` in PowerShell or `%USERPROFILE%` in Command
Prompt. The SDK may still consult normal OS credential stores or GitHub CLI
authentication when configured to use the logged-in user; session history
remains separate.

Each API request creates a temporary SDK session. The proxy deletes the session
when the response or external tool boundary completes, and a cleanup failure
fails the request rather than being silently ignored. Clients must resend
conversation history because the proxy does not retain conversations on the
server.

See [Session Isolation and
Authentication](docs/session-isolation-and-authentication.md) for token
authentication, custom homes, and the `--copilot-cli-url` caveat.

## Comparison

Use the following prompt with a web-enabled AI agent when you want a current
comparison rather than a static table that can become stale:

```text
Compare Copilot Proxy with the most relevant similar tools available today.

Start with the differentiators documented in this README: official Microsoft
Copilot SDK integration; isolated short-lived sessions and private Copilot
history; no retained conversation content; optional in-process keyword,
Levenshtein, semantic, and ONNX complexity routing across Copilot and Custom
Provider models; GitHub.com, custom GHE.com
(data residency), and GHES support; OpenAI Chat Completions, legacy Completions,
and Responses compatibility; Anthropic Messages compatibility; Custom Provider
and Azure Foundry passthrough; streaming, tools, multimodal inputs, direct TLS,
access-key protection, and per-user background-service installation.

Discover the current competitive set yourself. Include direct Copilot proxies,
OpenAI-compatible gateways, and relevant multi-provider gateways, but exclude
tools that do not substantially overlap with Copilot Proxy's use case unless a
brief note explains why they are still informative. Use a snapshot date and
current primary sources such as official documentation, repositories, releases,
and package metadata. Do not rely on stale star counts or old comparison tables.

Compare at least these aspects, based on the former table's topics and the
project's differentiators:
- backend approach: official SDK, direct API, reverse-engineered API, or gateway
- current project health and adoption, with dates and source links
- notable strengths and distinctive workflows
- OpenAI, Responses, Anthropic, tool-call, streaming, and multimodal compatibility
- Copilot model access and authentication behavior
- GitHub Enterprise Cloud data-residency hosts, business/enterprise accounts, and GHES
- Custom Provider model support and automatic model routing
- session isolation, conversation retention, prompt caching, and privacy properties
- access-key, TLS, secrets, and upstream credential handling
- packaging, dependencies, startup friction, and runtime footprint
- Windows, macOS, Linux, x64, and ARM64 release availability
- installation, service management, upgrade workflow, and operational complexity
- primary tradeoffs versus Copilot Proxy, with evidence

Give meaningful weight to a lightweight, easy-to-use, self-contained single
executable with few external runtime dependencies. Treat that as a concrete
operational advantage for local and single-user deployment, not merely as a
marketing claim, while acknowledging where a heavier gateway is better for
multi-user administration, centralized policy, quotas, billing, or high availability.

Separate verified documentation from live-test findings, mark unsupported or
uncertain claims clearly, and avoid declaring a universal winner. Return:
1. a concise methodology and snapshot date;
2. a comparison table;
3. a short best-fit summary by scenario;
4. a list of Copilot Proxy tradeoffs and gaps;
5. linked evidence for every material claim.
```

Enterprise support has two distinct levels: an `enterprise` or `business`
account-type selector routes an ordinary github.com subscription correctly; a
custom GitHub Enterprise Cloud hostname routes authentication and inference to a
data-residency tenant such as `tenant.ghe.com`. Copilot Proxy supports the
second case. A separate GitHub Enterprise Server appliance is a third mode: use
its native offline provider with `--copilot-ghes-host` and
`--copilot-ghes-token`, not `--copilot-github-host`.

GHES 3.22.3+ mode targets one appliance per proxy process. Multi-tenant routing
between several appliances is intentionally outside the single-user design.

Copilot Proxy is the best fit when you prefer the maintained official SDK,
per-request session cleanup, private Copilot history, direct TLS/access-key
controls, and explicit GHE Cloud data-residency support in one lightweight .NET
executable.

Tagged releases publish self-contained, single-file binaries for Windows, macOS,
and Linux on x64 and ARM64. Each release includes SHA-256 checksums. The release
workflow validates that the `vX.Y.Z` tag matches the central `VERSION` file and
runs the complete build/test suite before publishing. Signing is optional and
stage-specific: incomplete macOS credentials leave the macOS archive unsigned;
Apple signing credentials without notarization credentials produce a signed-only
macOS archive. Complete credentials produce a signed and notarized macOS
executable. Windows executables are Azure Artifact-signed when the complete OIDC
and Artifact Signing configuration is present; otherwise they remain unsigned.

## Responsible Use

This project is not affiliated with GitHub or Microsoft. The OpenAI- and
Anthropic-compatible compatibility surface is provided by this project, not by a
separately documented GitHub public API. The Copilot SDK is officially
maintained, but model availability, account policies, and SDK/runtime behavior
can change. Use the proxy with your own licensed account, follow the GitHub
Copilot Terms and Acceptable Use Policies, and avoid rapid, bulk, or
quota-cycling automation. GitHub may rate-limit or restrict account access. Do
not expose an unprotected listener to an untrusted network.

## Documentation

- [Configuration](docs/configuration.md)
- [CLI Help Overview](docs/CLI-Help-Overview.md)
- [Local Auto-Routing](docs/auto-routing.md)
- [API Compatibility](docs/api-compatibility.md)
- [Session Isolation and
  Authentication](docs/session-isolation-and-authentication.md)
- [Development and Publishing](docs/development.md)
- [Third-Party Notices and RouteLLM Citation](THIRD_PARTY_NOTICES.md)

## Technologies

- C# and .NET 11
- ASP.NET Core Minimal APIs
- Microsoft Copilot SDK v2
- ONNX Runtime and Microsoft ML tokenizers
- System.CommandLine
- xUnit and ASP.NET Core TestHost

## Report Bugs

Open an issue with reproduction steps, the client/API shape used, the selected
model, and the relevant non-sensitive log output. Do not include access tokens
or private prompts.

## Sponsor

If you are using the tool but are unable to contribute technically, please
consider promoting it and donating an amount that reflects its value to you. You
can do so either via PayPal

[![Donate via
PayPal](https://www.paypalobjects.com/en_US/i/btn/btn_donate_LG.gif)](https://www.paypal.com/donate/?hosted_button_id=JVG7PFJ8DMW7J)

or via [GitHub Sponsors](https://github.com/sponsors/thgossler).

## Contributing

Contributions are welcome. Please open an issue for larger changes before
submitting a pull request.

1. Fork the repository.
2. Create a focused branch.
3. Add or update tests for the behavior you change.
4. Run `dotnet test copilot-proxy.sln -c Release`.
5. Open a pull request with a clear description and validation evidence.

## License

This project is licensed under the [MIT License](LICENSE).

<!-- MARKDOWN LINKS & IMAGES (https://www.markdownguide.org/basic-syntax/#reference-style-links) -->
[contributors-shield]:
    https://img.shields.io/github/contributors/thgossler/copilot-proxy.svg
[contributors-url]:
    https://github.com/thgossler/copilot-proxy/graphs/contributors
[forks-shield]: https://img.shields.io/github/forks/thgossler/copilot-proxy.svg
[forks-url]: https://github.com/thgossler/copilot-proxy/network/members
[stars-shield]: https://img.shields.io/github/stars/thgossler/copilot-proxy.svg
[stars-url]: https://github.com/thgossler/copilot-proxy/stargazers
[issues-shield]:
    https://img.shields.io/github/issues/thgossler/copilot-proxy.svg
[issues-url]: https://github.com/thgossler/copilot-proxy/issues
[license-shield]:
    https://img.shields.io/github/license/thgossler/copilot-proxy.svg
[license-url]: https://github.com/thgossler/copilot-proxy/blob/master/LICENSE
