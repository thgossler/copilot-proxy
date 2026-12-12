# Session Isolation and Authentication

## Isolation model

Copilot Proxy launches its managed Copilot runtime with a dedicated data
directory:

| Platform      | Default directory                      |
| ------------- | -------------------------------------- |
| macOS / Linux | `~/.copilot-proxy/copilot`             |
| Windows       | `%USERPROFILE%\.copilot-proxy\copilot` |

This is separate from the default Copilot CLI and VS Code Copilot home. As a
result, proxy requests are not listed in the regular Copilot CLI or VS Code chat
history. Explicit values passed to `--copilot-home` and `--copilot-cwd` can use
`~`, `~/path`, or `~\path` because Copilot Proxy expands them after parsing.
This support does not depend on the shell; native `cmd.exe` itself does not
expand tilde paths. Prefer `%USERPROFILE%` in Command Prompt and `$HOME` in
PowerShell.

The directory stores proxy-scoped Copilot login configuration, runtime logs,
cache, and temporary session state. The proxy creates one stateless SDK session
per request and attempts to delete that session after the request completes,
including requests that pause at an external tool boundary. A cleanup failure is
surfaced as a request failure rather than being silently ignored.

Override the location with:

```bash
--copilot-home /path/to/private/proxy-copilot-home
```

## Proxy authentication

Copilot login configuration and session state are scoped to the proxy-owned
home; underlying credentials may still come from the OS credential store or
GitHub CLI as configured. Log in before starting the proxy:

```text
dotnet run --project CopilotProxy -- login
```

For GitHub Enterprise Cloud with data residency:

```text
dotnet run --project CopilotProxy -- --copilot-github-host https://example.ghe.com login
```

Authentication modes:

```text
dotnet run --project CopilotProxy -- login --device-code
dotnet run --project CopilotProxy -- login --web-flow
dotnet run --project CopilotProxy -- login --with-token
```

`--with-token` reads from standard input. On macOS/Linux, `dotnet run --project
CopilotProxy -- login --with-token < token.txt` is typical. In PowerShell, use
`Get-Content -Raw token.txt | dotnet run --project CopilotProxy -- login
--with-token`.

Proxy options are global options, so place them after `--` and before
subcommands such as `login` or `list-models`. Login mode options belong after
the `login` subcommand.

GitHub Enterprise Server 3.22.3+ uses a separate offline provider mode and does
not use the login flow above. Configure `COPILOT_PROVIDER_GHES_HOST` and
`COPILOT_PROVIDER_GHES_TOKEN` (or the matching `--copilot-ghes-*` options), then
use `list-models` to validate the token and provider connection. Copilot Proxy
sets `COPILOT_OFFLINE=true` automatically, disables cloud logged-in-user auth for
the SDK client, and keeps GHES PATs in the same protected per-user service
configuration used for other service secrets. GHES support is fully implemented
but not yet live-tested against an appliance.

The `login` command starts the Copilot CLI with `COPILOT_HOME` pointing at the
proxy data directory. The proxy does not copy or merge the shared CLI history
database. Depending on SDK settings and the operating system, Copilot may use
the normal OS credential store or GitHub CLI authentication; this does not make
the separate proxy session history visible to those clients.

For automation, set a token in the proxy process environment:

macOS/Linux:

```bash
export COPILOT_GITHUB_TOKEN='<token>'
```

Windows PowerShell:

```powershell
$env:COPILOT_GITHUB_TOKEN = "<token>"
```

The default `copilot` executable is resolved through `PATH`. On Windows, native
`.exe` commands and `.cmd`/`.bat` shims from `PATHEXT` are supported. A specific
executable can be selected with `--copilot-cli-path`, for example
`C:\Tools\copilot.exe`.

Supported token types follow the Copilot CLI requirements. Fine-grained PATs
must include the Copilot Requests permission. With the default logged-in-user
behavior, the SDK also accepts `GH_TOKEN` or `GITHUB_TOKEN`. If
`--copilot-use-logged-in-user false` is set, provide an explicit token through
`--copilot-github-token`; environment-token fallback is disabled.

## External runtimes

`--copilot-cli-url` attaches to an already-running Copilot runtime. The proxy
cannot change that runtime's `COPILOT_HOME`, so it cannot guarantee isolation
for an external process. Start the external runtime with its own dedicated
`COPILOT_HOME` when using this mode, and do not share that directory with the
Copilot CLI or VS Code.

## What isolation does not mean

- It does not make requests anonymous to GitHub Copilot. The configured account
  still supplies authentication and quota usage.
- It does not protect an externally exposed proxy. Keep the server bound to
  `127.0.0.1` unless a separate authentication layer is added.
- It does not provide server-side conversation persistence. Clients must resend
  conversation history when a request depends on earlier turns.
