# Development

## Prerequisites

- .NET 11 SDK
- GitHub Copilot CLI
- A GitHub Copilot subscription

Restore and build:

```bash
dotnet restore copilot-proxy.sln
dotnet build copilot-proxy.sln -c Release
```

## Test

```bash
dotnet test copilot-proxy.sln -c Release
```

The tests cover:

- OpenAI and Anthropic request/response contracts
- Responses API output and event ordering
- reasoning-model configuration forwarding across supported APIs
- reasoning and thinking behavior
- buffered and streaming tool calls
- malformed request handling and protocol errors
- isolated Copilot homes and native tool declarations
- Azure passthrough and model negotiation
- SDK v2 runtime/client/session contracts
- Linux systemd, macOS launchd, and Windows Task Scheduler definitions
- managed authentication health and protected re-authentication scripts
- GHES provider environment, option binding, conflict validation, login behavior,
  provider health probing, and OAuth-prompt suppression
- keyword/Levenshtein routing normalization, typo limits, route conflicts,
  configuration validation, semantic coexistence, dispatch, and routing headers

## Run locally

The command is the same in Bash, zsh, PowerShell, and Command Prompt:

```text
dotnet run --project CopilotProxy -- --host 127.0.0.1 --port 31415
```

## Publish

Windows:

```text
dotnet publish CopilotProxy/CopilotProxy.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true
dotnet publish CopilotProxy/CopilotProxy.csproj -c Release -r win-arm64 -p:PublishSingleFile=true -p:SelfContained=true
```

macOS:

```text
dotnet publish CopilotProxy/CopilotProxy.csproj -c Release -r osx-x64 -p:PublishSingleFile=true -p:SelfContained=true
dotnet publish CopilotProxy/CopilotProxy.csproj -c Release -r osx-arm64 -p:PublishSingleFile=true -p:SelfContained=true
```

Linux:

```text
dotnet publish CopilotProxy/CopilotProxy.csproj -c Release -r linux-x64 -p:PublishSingleFile=true -p:SelfContained=true
dotnet publish CopilotProxy/CopilotProxy.csproj -c Release -r linux-arm64 -p:PublishSingleFile=true -p:SelfContained=true
```

Run each publish on any supported .NET SDK host, or use the matching .NET
runtime identifier in cross-compilation tooling. Trimming is intentionally not
enabled because the API surface uses reflection-based JSON serialization.

## Release signing

The tag-triggered release workflow builds each runtime identifier on its native
OS runner. Signing is automatic but optional and produces three macOS states:

- No complete signing credential set: unsigned.
- Certificate, password, and signing identity: signed but not notarized.
- The signing set plus Apple notarization credentials: signed and notarized.

Windows is unsigned unless the complete Azure OIDC and Artifact Signing
configuration is available. Build and publish complete before any signing
credentials or cloud sessions are introduced, and temporary keychains and Azure
sessions are cleaned up before packaging.

macOS signing requires these repository secrets:

```text
APPLE_CERTIFICATE_P12_BASE64
APPLE_CERTIFICATE_PASSWORD
APPLE_SIGNING_IDENTITY
```

Apple notarization additionally requires:

```text
APPLE_ID
APPLE_TEAM_ID
APPLE_APP_PASSWORD
```

The certificate must be a Developer ID Application `.p12` exported as base64.
The workflow imports it into a temporary keychain, signs the `CopilotProxy`
Mach-O executable with the hardened runtime and
[scripts/macos-entitlements.plist](../scripts/macos-entitlements.plist), and
submits that signed executable to Apple's notary service. Bare executables cannot
carry a stapled ticket; Gatekeeper checks the notarization ticket online on first
run. The release archive itself is created only after signing and notarization.

Windows signing uses Azure Artifact Signing with GitHub OIDC. Configure these
repository secrets:

```text
AZURE_CLIENT_ID
AZURE_TENANT_ID
AZURE_SUBSCRIPTION_ID
```

Also configure these repository variables:

```text
AZURE_CODESIGNING_ENDPOINT
AZURE_CODESIGNING_ACCOUNT
AZURE_CODESIGNING_PROFILE
```

The Azure identity needs permission to use the configured Artifact Signing
account and certificate profile. The workflow signs and verifies the PE
executable before packaging it. The final release job creates `SHA256SUMS` only
after all platform artifacts have been downloaded.

## Project structure

```text
CopilotProxy/
  Cli/              Command definition, parsing, and one-shot operations
  Endpoints/        OpenAI and Anthropic HTTP endpoint adapters
  Hosting/          Dependency injection, middleware, and web-host composition
  Models/           External OpenAI and Anthropic DTOs
  Services/         Copilot SDK orchestration, runtime configuration, mapping, SSE, and per-user service management
    CopilotBackend.cs
                    Per-request Copilot session orchestration
    CopilotRuntimeConfiguration.cs
                    Copilot client, environment, provider, and tool setup
    CopilotBackendContracts.cs
                    Protocol-neutral request/result contracts
    CopilotToolMapper.cs
                    SDK tool-request normalization
    EphemeralSessionCleanup.cs
                    Isolated session deletion and disposal
    ContentKeywordMatcher.cs
                    Deterministic keyword and Levenshtein route matching
    AutoModelResolver.cs
                    Keyword, semantic, complexity, and fallback precedence
CopilotProxy.Tests/
  Contract and integration tests
docs/
  Detailed configuration and compatibility documentation
images/
  Project logo assets
```

