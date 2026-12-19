# Configuration

## Server options

The default log threshold is `Warning`, so normal startup and one-shot commands do not emit informational log lines. Use `--log-level Information` (or another supported level) to enable detailed output. Console entries use one physical line with a local timestamp including milliseconds and the managed thread ID, for example `2026-12-17 01:01:09.270 [1] INFO:`. The uppercase severity token is colorized on interactive terminals; redirected output remains ANSI-free. Exception text and other embedded line breaks are escaped so each event remains one line.

| Option    |     Default | Description                                        |
| --------- | ----------: | -------------------------------------------------- |
| `--host`  | `127.0.0.1` | Interface to bind. Keep loopback for local-only use. |
| `--port`  |     `31415` | HTTP or HTTPS port.                                |
| `--model` |        none | Default model when a client omits one.             |

Port `31415` is easy to remember from the opening digits of pi and avoids the
widely used Ollama port `11434`. It is not collision-proof: another local
process may still use it, in which case pass `--port <port>` explicitly.
| `--access-key` |          none | Optional shared key required for `/v1` requests. |
| `--https` |     `false` | Replace the HTTP listener with HTTPS.       |
| `--tls-trust-dev-certificate` |         `false` | Create/trust the standard .NET dev certificate. |
| `--log-level`  | `Information` | Proxy logging level.                         |

`COPILOT_PROXY_ACCESS_KEY` supplies the default access key without putting the
secret in command-line arguments. Authentication is disabled when neither the
option nor environment variable is set, preserving local compatibility. When
configured, the key is accepted through either `Authorization: Bearer <key>` or
`x-api-key: <key>`. CORS preflight requests and the public `/health` endpoint do
not require the key.

## Background service

Use the built self-contained executable for a per-user installation:

```text
./CopilotProxy --host 127.0.0.1 --port 31415 service install
CopilotProxy service status
CopilotProxy service restart
CopilotProxy service uninstall
```

Global server options placed before `service install` are stored in
`~/.copilot-proxy/service/service-options.json`. The macOS/Linux
`install.sh`/`run.sh` workflow preserves that file during reinstall and accepts
`--auto-routing-config FILE` when the saved routing policy should be replaced.
The `--kill` launcher option stops the existing process before rebuilding and
does not clear service settings. The file is `0600` on macOS/Linux and uses an
explicit owner-only ACL on Windows. Secrets such as
access keys, certificate passwords, GitHub tokens, and GHES tokens are kept
out of generated systemd, launchd, Task Scheduler, and shell-script command
lines.

The platform backend is selected automatically:

- Linux: `~/.config/systemd/user/copilot-proxy.service`, with `Restart=always`
- macOS: `~/Library/LaunchAgents/com.thomasgossler.copilot-proxy.plist`, with
  `RunAtLoad` and `KeepAlive`
- Windows: current-user Task Scheduler task `CopilotProxy`, with
  restart-on-failure and a logon trigger

Use `service start` and `service stop` for the installed definition. Installation
runs in the current user context and does not require elevation. Headless Linux
systems that need to start the task before login require
`loginctl enable-linger "$(whoami)"` once.

The managed process uses the Copilot runtime's normal token refresh behavior and
checks authentication every five minutes. If refresh can no longer proceed, it
opens a current-user terminal and displays a dedicated explanation before
running the isolated login flow. A successful login restarts the service. On a
headless machine without a terminal emulator, use the logged command or run
`CopilotProxy service reauth` manually. Explicit `--copilot-github-token` values
cannot be replaced by interactive login; update the stored service token and
restart instead. GHES mode uses `COPILOT_PROVIDER_GHES_TOKEN`; it probes model
discovery at startup and every five minutes instead of polling cloud OAuth
status. It never opens an interactive login terminal for GHES. Rotate the token
in the protected service configuration and restart the service when a probe
fails because the PAT is expired or revoked.

For a network-accessible deployment:

macOS/Linux:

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

Use direct HTTPS or a TLS reverse proxy for public or untrusted-network access.
Non-loopback bindings without TLS or an access key produce a startup warning.
The access key is not forwarded to Copilot or logged by the proxy; rotate it by
updating the environment variable and restarting the process.

## TLS options

```text
--https
--tls-trust-dev-certificate
--tls-certificate-path <server.pfx|server.pem>
--tls-certificate-key-path <server.key>
--tls-certificate-password <secret>
--tls-certificate-thumbprint <sha1-thumbprint>
--tls-certificate-store <My>
--tls-certificate-store-location <CurrentUser|LocalMachine>
--tls-certificate-san <dns-name-or-ip-address>
```

`--https` enables a single HTTPS listener and replaces HTTP on the configured
host and port. Supplying a certificate path, key path, thumbprint, or SAN also
enables HTTPS.

When no explicit certificate source is configured, the proxy selects a valid
ASP.NET Core HTTPS development certificate from the current user's certificate
store. If none exists, it generates a self-signed certificate and attempts to
persist it in that store for reuse. For an opt-in setup that creates and trusts
the standard development certificate during startup, use:

```bash
dotnet run --project CopilotProxy -- --host localhost --https --tls-trust-dev-certificate
```

This runs `dotnet dev-certs https --trust`, may display a one-time operating
system trust prompt, and requires the .NET SDK. It requires `--host localhost`
so the selected identity remains compatible across supported .NET developer-
certificate versions. Trusting a certificate changes the current user's OS trust
store, so plain `--https` never performs that action automatically. Without
`--tls-trust-dev-certificate`, a proxy-generated fallback remains self-signed and can be
rejected by browsers or strict clients until explicitly trusted. Use a
CA-issued certificate for public or production access.

PFX/P12 files use the first certificate file option:

```bash
dotnet run --project CopilotProxy -- --https --tls-certificate-path ./server.pfx
```

PEM certificate and private-key files can be separate:

```bash
dotnet run --project CopilotProxy -- --https \
  --tls-certificate-path ./server.pem \
  --tls-certificate-key-path ./server.key
```

A password-protected PFX or PEM key prompts on an interactive terminal without
echoing the value. For unattended service startup, set
`COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD`. The
`--tls-certificate-password` option takes precedence, but can be exposed through
shell history or process listings, so the environment variable is preferred.
Redirected input without a supplied password produces an actionable startup
error instead of blocking.

To select a certificate already installed in an operating-system certificate
store:

```text
dotnet run --project CopilotProxy -- --https --tls-certificate-thumbprint <thumbprint> --tls-certificate-store My --tls-certificate-store-location CurrentUser
```

Certificate store location and name are parsed through the .NET
`StoreLocation` and `StoreName` values. The certificate must be valid now and
contain a private key.

For generated self-signed certificates, repeat `--tls-certificate-san` for each
DNS name or IP address clients use. This selects generated-certificate mode
instead of the standard development certificate; a persisted generated
certificate is reused when it still covers every requested name. A self-signed
certificate still requires explicit client trust; use a certificate issued for
the client-facing name for production.

```bash
dotnet run --project CopilotProxy -- --host 0.0.0.0 --https \
  --tls-certificate-san proxy.example.com \
  --tls-certificate-san 192.168.1.20
```

## Copilot runtime options

```text
--copilot-cli-path <path>
--copilot-cli-args <args...>
--copilot-cli-url <url>
--copilot-port <port>
--copilot-stdio
--copilot-auto-start true|false
--copilot-cwd <dir>
--copilot-home <dir>
--copilot-log-level <level>
--copilot-github-host <hostname-or-url>
--copilot-github-token <token>
--copilot-use-logged-in-user true|false
--copilot-ghes-host <hostname-or-url>
--copilot-ghes-token <token>
--copilot-env KEY=VALUE
--copilot-native-history true|false
```

`--copilot-native-history` (default `true`) replays the client's conversation
as native Copilot session turns, including tool requests and tool results. Set
it to `false` to send earlier turns as a single flattened transcript instead.
The proxy also falls back to the transcript automatically when a conversation
cannot be imported, for example when it ends with an assistant prefill.

Managed runtimes default to the current user's `.copilot-proxy/copilot`
directory: `~/.copilot-proxy/copilot` on macOS/Linux and
`%USERPROFILE%\.copilot-proxy\copilot` on Windows. Copilot Proxy explicitly
expands arguments beginning with `~`, `~/`, or `~\`; this is application
behavior, not a feature of `cmd.exe`. PowerShell may expand home-relative paths
in provider contexts, but use `%USERPROFILE%` in Command Prompt or `$HOME` in
PowerShell for shell-native Windows examples. See [Session Isolation and
Authentication](session-isolation-and-authentication.md).

The `copilot` executable is resolved from `PATH`. On Windows, `PATHEXT` `.exe`,
`.cmd`, and `.bat` entries are recognized; use `--copilot-cli-path` for a fully
qualified path. Root proxy options belong before `login` or `list-models`.

`login --force` runs the requested `--device-code`, `--web-flow`, or
`--with-token` mode without reusing ambient token environment variables. When an
interactive terminal is available, it also offers GitHub.com and GitHub
Enterprise Cloud provider selection. Browser and device-code URLs request
GitHub's account picker so an existing browser cookie does not silently choose
the previous account. An explicitly configured `--copilot-github-token` takes
precedence at runtime and must be removed before forced interactive login can
replace it. Non-interactive token input defaults to the configured host, or to
GitHub.com when no host was configured.

Examples:

macOS/Linux:

```bash
dotnet run --project CopilotProxy -- --copilot-home "$HOME/private/copilot" login
```

Windows PowerShell:

```powershell
dotnet run --project CopilotProxy -- --copilot-home "$HOME\private\copilot" list-models
```

Windows Command Prompt:

```bat
dotnet run --project CopilotProxy -- --copilot-home "%USERPROFILE%\private\copilot" login
```

## GitHub Enterprise Server provider

GitHub Enterprise Server mode requires GHES 3.22.3 or later with an
administrator-configured Copilot model provider. The GHES setup is performed on
the appliance with `ghe-config`; Copilot Proxy only configures the client-side
runtime connection.

macOS/Linux:

```bash
export COPILOT_PROVIDER_GHES_HOST=https://ghes.example.com
export COPILOT_PROVIDER_GHES_TOKEN="$(gh auth token --hostname ghes.example.com)"
dotnet run --project CopilotProxy -- list-models
```

Windows PowerShell:

```powershell
$env:COPILOT_PROVIDER_GHES_HOST = "https://ghes.example.com"
$env:COPILOT_PROVIDER_GHES_TOKEN = gh auth token --hostname ghes.example.com
dotnet run --project CopilotProxy -- list-models
```

Equivalent explicit options are `--copilot-ghes-host` and
`--copilot-ghes-token`. Prefer the environment variable for the token so it is
not exposed through process listings or shell history. When installing a service,
options captured from the environment are serialized into the protected per-user
service configuration file.

Both values are required. Copilot Proxy normalizes the host, sets
`COPILOT_OFFLINE=true`, and sets the native Copilot CLI variables
`COPILOT_PROVIDER_GHES_HOST` and `COPILOT_PROVIDER_GHES_TOKEN` on the managed
runtime. It rejects combinations with `--copilot-github-host`,
`--copilot-github-token`, or proxy-level Custom Provider settings because those select a
different authentication/provider mode.

GHES uses a static PAT and has no Copilot OAuth login flow. Consequently,
`login` and `service reauth` return an actionable error in GHES mode. Startup and
the managed-service health loop use model discovery to validate connectivity
and the token; a failed probe identifies the provider/token rather than opening a
cloud login flow. Rotate the token before restarting
the service. A private GHES certificate authority can be supplied through the
standard `NODE_EXTRA_CA_CERTS` environment setting or installed into the current
user/system trust store.

Cloud-only features are unavailable in GHES offline mode, including cloud model
selection and cloud telemetry. The proxy targets one GHES appliance per process.
See GitHub's
[Set up GitHub Copilot CLI for GitHub Enterprise Server](https://docs.github.com/en/enterprise-server@3.22/copilot/copilot-on-ghes/set-up-copilot-cli) 
for appliance-side prerequisites and provider setup.

## Custom Provider

```text
dotnet run --project CopilotProxy -- --custom-provider-type openai --custom-provider-wire-api chat-completions --custom-provider-base-url http://127.0.0.1:8000/v1 --custom-provider-api-key local
```

Supported options:

```text
--custom-provider-type <openai|azure|anthropic>
--custom-provider-wire-api <chat-completions|responses>
--custom-provider-base-url <url>
--custom-provider-api-key <secret>
--custom-provider-bearer-token <secret>
--custom-provider-azure-api-version <version>
--custom-provider-header KEY=VALUE
```

Outside auto-routing, the Custom Provider configuration is applied to every Copilot SDK session through the runtime's named provider API.

When `--auto-routing-complexity` contains one or more `custom:<model>` complexity targets, the same base URL, credential, and header options configure the direct OpenAI-compatible connection for those targets. They are not installed as a process-wide provider configuration on Copilot sessions. The model target prefix is `custom:`, not `openai:`, to distinguish a custom endpoint from the OpenAI wire protocol it uses.

The connection values can come from `COPILOT_PROXY_CUSTOM_BASE_URL`, `COPILOT_PROXY_CUSTOM_API_KEY`, or `COPILOT_PROXY_CUSTOM_BEARER_TOKEN`; explicit CLI options take precedence. See [Local Auto-Routing](auto-routing.md) for keyword/Levenshtein routing, semantic routing, complexity routing, and context-window behavior.

## Azure AI Foundry passthrough

Configure specific deployment names that should bypass the Copilot SDK:

macOS/Linux:

```bash
dotnet run --project CopilotProxy -- --azure-foundry-endpoint https://resource.openai.azure.com --azure-foundry-api-key "$AZURE_FOUNDRY_API_KEY" --azure-foundry-api-version 2024-10-21 --azure-foundry-deployments gpt-deployment text-embed-large
```

Windows PowerShell:

```powershell
dotnet run --project CopilotProxy -- --azure-foundry-endpoint https://resource.openai.azure.com --azure-foundry-api-key $env:AZURE_FOUNDRY_API_KEY --azure-foundry-api-version 2024-10-21 --azure-foundry-deployments gpt-deployment text-embed-large
```

Passthrough supports chat completions, embeddings, image generation, Responses,
and Anthropic Messages for configured deployment names.
