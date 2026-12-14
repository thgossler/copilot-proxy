# Shared Windows entry point for starting a coding client against Copilot Proxy.
# Usage: copilot-proxy-client.ps1 <claude|copilot|opencode> [[model] client arguments...]
# Reuses a healthy proxy or builds/starts one; COPILOT_PROXY_* variables control port, key, configuration, and args.
# Agent state is isolated below scripts/clients/.agents instead of the user's normal client directories.

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($args.Count -lt 1 -or @("claude", "copilot", "opencode") -notcontains [string]$args[0]) {
    throw "Expected one of: claude, copilot, opencode"
}
$Client = [string]$args[0]
$AgentArgs = @($args | Select-Object -Skip 1)

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$clientsDir = (Resolve-Path (Join-Path $scriptDir "..")).Path
$repoDir = (Resolve-Path (Join-Path $clientsDir "../..")).Path
$hostName = "127.0.0.1"
$port = if ($env:COPILOT_PROXY_PORT) { $env:COPILOT_PROXY_PORT } else { "31415" }
$proxyUrl = "http://${hostName}:${port}"
$key = if ($env:COPILOT_PROXY_ACCESS_KEY) { $env:COPILOT_PROXY_ACCESS_KEY } else { "copilot-proxy-local" }
$configuration = if ($env:COPILOT_PROXY_CONFIGURATION) { $env:COPILOT_PROXY_CONFIGURATION } else { "Release" }
$stateDir = if ($env:COPILOT_PROXY_TEST_STATE_DIR) { $env:COPILOT_PROXY_TEST_STATE_DIR } else { Join-Path $clientsDir ".agents" }
$logPath = Join-Path $stateDir "copilot-proxy.log"
$errorLogPath = Join-Path $stateDir "copilot-proxy-error.log"
$models = $null
$proxyProcess = $null

function Write-Info([string]$Message) {
    Write-Host "==> $Message" -ForegroundColor Blue
}

function Require-Command([string]$Name, [string]$InstallHint) {
    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "'$Name' is not installed or not on PATH. $InstallHint"
    }
}

function Invoke-ProxyRequest([string]$Path) {
    $headers = @{ Authorization = "Bearer $key" }
    return Invoke-RestMethod -Method Get -Uri "$proxyUrl$Path" -Headers $headers
}

function Load-Models {
    $script:models = Invoke-ProxyRequest "/v1/models"
    if (-not $script:models.data) {
        throw "Copilot Proxy returned no models."
    }
}

function Start-Proxy {
    New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
    try {
        Invoke-ProxyRequest "/health" | Out-Null
        Write-Info "Reusing running Copilot Proxy at $proxyUrl"
        Load-Models
        return
    }
    catch {
        # A new instance is started below when the port is not healthy.
    }

    Write-Info "Building Copilot Proxy ($configuration)"
    & dotnet build (Join-Path $repoDir "CopilotProxy/CopilotProxy.csproj") --configuration $configuration --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed."
    }

    $outputRoot = Join-Path $repoDir "CopilotProxy/bin/$configuration"
    $executable = Get-ChildItem $outputRoot -Filter "CopilotProxy.exe" -Recurse -File -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty FullName
    if (-not $executable) {
        throw "Proxy executable not found under $outputRoot."
    }

    $proxyArgs = @("--host", $hostName, "--port", $port)
    if ($env:COPILOT_PROXY_ARGS) {
        # Whitespace-splitting matches the documented use for simple option/value pairs.
        $proxyArgs += $env:COPILOT_PROXY_ARGS.Trim() -split '\s+'
    }

    Write-Info "Starting Copilot Proxy at $proxyUrl (log: $logPath)"
    $script:proxyProcess = Start-Process -FilePath $executable -ArgumentList $proxyArgs `
        -RedirectStandardOutput $logPath -RedirectStandardError $errorLogPath -PassThru

    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        Start-Sleep -Seconds 1
        try {
            Invoke-ProxyRequest "/health" | Out-Null
            Load-Models
            return
        }
        catch {
            if ($script:proxyProcess.HasExited) {
                $tail = @($logPath, $errorLogPath) | Where-Object { Test-Path $_ } | ForEach-Object { Get-Content $_ -Tail 30 } | Out-String
                throw "Copilot Proxy exited during startup. $tail"
            }
        }
    }
    throw "Copilot Proxy did not become healthy within 60 seconds. See $logPath"
}

function Select-Model([string]$Requested) {
    $ids = @($script:models.data | ForEach-Object { [string]$_.id })
    if ($Requested) {
        if ($ids -notcontains $Requested) {
            throw "Model '$Requested' is not available. Available: $($ids -join ' ')"
        }
        return $Requested
    }

    for ($index = 0; $index -lt $ids.Count; $index++) {
        Write-Host ("  {0,2}. {1}" -f ($index + 1), $ids[$index])
    }
    $selection = Read-Host "Model number"
    $number = 0
    if (-not [int]::TryParse($selection, [ref]$number) -or $number -lt 1 -or $number -gt $ids.Count) {
        throw "Invalid model selection."
    }
    return $ids[$number - 1]
}

function Get-Model([string]$Id) {
    return $script:models.data | Where-Object { $_.id -eq $Id } | Select-Object -First 1
}

function Show-Model([object]$Model) {
    Write-Info "Model: $($Model.id) (context: $($Model.context_window) tokens, prompt: $($Model.max_prompt_tokens), output: $($Model.max_output_tokens))"
}

function Invoke-Client([string]$Name, [string[]]$Arguments) {
    & $Name @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Name exited with code $LASTEXITCODE"
    }
}

Require-Command dotnet "Install the .NET 11 SDK."

$requestedModel = $null
if ($AgentArgs -and $AgentArgs.Count -gt 0 -and -not $AgentArgs[0].StartsWith("-")) {
    $requestedModel = $AgentArgs[0]
    $AgentArgs = @($AgentArgs | Select-Object -Skip 1)
}

try {
    Start-Proxy
    $selectedModel = Select-Model $requestedModel
    $model = Get-Model $selectedModel
    Show-Model $model

    switch ($Client) {
        "claude" {
            Require-Command claude "Install Claude Code: https://code.claude.com/docs"
            $fastModel = if ($env:CLAUDE_FAST_MODEL) { $env:CLAUDE_FAST_MODEL } elseif (Get-Model "claude-haiku-4.5") { "claude-haiku-4.5" } else { $selectedModel }
            if (-not (Get-Model $fastModel)) {
                throw "CLAUDE_FAST_MODEL '$fastModel' is not available."
            }

            $env:CLAUDE_CONFIG_DIR = Join-Path $stateDir "claude"
            New-Item -ItemType Directory -Force -Path $env:CLAUDE_CONFIG_DIR | Out-Null
            $claudeState = Join-Path $env:CLAUDE_CONFIG_DIR ".claude.json"
            if (-not (Test-Path $claudeState)) {
                @{ hasCompletedOnboarding = $true } | ConvertTo-Json | Set-Content -Path $claudeState -Encoding UTF8
            }

            "ANTHROPIC_API_KEY", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY" |
                ForEach-Object { Remove-Item "Env:$_" -ErrorAction SilentlyContinue }
            $env:ANTHROPIC_BASE_URL = $proxyUrl
            $env:ANTHROPIC_AUTH_TOKEN = $key
            $env:ANTHROPIC_MODEL = $selectedModel
            $env:ANTHROPIC_DEFAULT_OPUS_MODEL = $selectedModel
            $env:ANTHROPIC_DEFAULT_SONNET_MODEL = $selectedModel
            $env:ANTHROPIC_DEFAULT_HAIKU_MODEL = $fastModel
            $env:DISABLE_TELEMETRY = "1"
            $env:DISABLE_AUTOUPDATER = "1"
            $env:CLAUDE_CODE_PROVIDER_MANAGED_BY_HOST = "1"
            $env:CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC = "1"
            if ($model.max_prompt_tokens) {
                $promptLimit = [int64]$model.max_prompt_tokens
                if ($promptLimit -ge 100000) {
                    $env:CLAUDE_CODE_AUTO_COMPACT_WINDOW = [string]$promptLimit
                }
                else {
                    Write-Warning "$selectedModel accepts only $promptLimit prompt tokens; Claude Code may exceed it before auto-compacting."
                }
            }

            Write-Info "Starting Claude Code in $((Get-Location).Path) (background model: $fastModel)"
            Invoke-Client "claude" $AgentArgs
        }

        "copilot" {
            Require-Command copilot "Install GitHub Copilot CLI: https://github.com/github/copilot-cli"
            if ($env:COPILOT_PROVIDER_TYPE) {
                $providerType = $env:COPILOT_PROVIDER_TYPE
            }
            elseif ($selectedModel -like "claude-*") {
                $providerType = "anthropic"
            }
            else {
                $providerType = "openai"
            }

            if ($env:COPILOT_PROVIDER_WIRE_API) {
                $wireApi = $env:COPILOT_PROVIDER_WIRE_API
            }
            elseif ($selectedModel -like "gpt-*" -or $selectedModel -like "*codex*") {
                $wireApi = "responses"
            }
            else {
                $wireApi = "completions"
            }

            $env:COPILOT_HOME = Join-Path $stateDir "copilot-cli"
            New-Item -ItemType Directory -Force -Path $env:COPILOT_HOME | Out-Null
            $env:COPILOT_OFFLINE = "true"
            $env:COPILOT_PROVIDER_TYPE = $providerType
            if ($providerType -eq "anthropic") {
                $env:COPILOT_PROVIDER_BASE_URL = $proxyUrl
                Remove-Item Env:COPILOT_PROVIDER_WIRE_API -ErrorAction SilentlyContinue
            }
            else {
                $env:COPILOT_PROVIDER_BASE_URL = "$proxyUrl/v1"
                $env:COPILOT_PROVIDER_WIRE_API = $wireApi
            }
            Remove-Item Env:COPILOT_PROVIDER_BEARER_TOKEN -ErrorAction SilentlyContinue
            Remove-Item Env:COPILOT_PROVIDER_API_KEY_COMMAND -ErrorAction SilentlyContinue
            $env:COPILOT_PROVIDER_API_KEY = $key
            $env:COPILOT_MODEL = $selectedModel
            if ($model.max_prompt_tokens) { $env:COPILOT_PROVIDER_MAX_PROMPT_TOKENS = [string]$model.max_prompt_tokens }
            if ($model.max_output_tokens) { $env:COPILOT_PROVIDER_MAX_OUTPUT_TOKENS = [string]$model.max_output_tokens }

            $wireSummary = if ($env:COPILOT_PROVIDER_WIRE_API) { ", wire API: $env:COPILOT_PROVIDER_WIRE_API" } else { "" }
            Write-Info "Starting Copilot CLI in $((Get-Location).Path) (provider: $providerType$wireSummary)"
            Invoke-Client "copilot" $AgentArgs
        }

        "opencode" {
            Require-Command opencode "Install OpenCode: https://opencode.ai/docs"
            $opencodeRoot = Join-Path $stateDir "opencode"
            $env:XDG_CONFIG_HOME = Join-Path $opencodeRoot "config"
            $env:XDG_DATA_HOME = Join-Path $opencodeRoot "data"
            $env:XDG_STATE_HOME = Join-Path $opencodeRoot "state"
            $env:XDG_CACHE_HOME = Join-Path $opencodeRoot "cache"
            $configDir = Join-Path $env:XDG_CONFIG_HOME "opencode"
            New-Item -ItemType Directory -Force -Path $configDir, $env:XDG_DATA_HOME, $env:XDG_STATE_HOME, $env:XDG_CACHE_HOME | Out-Null
            $configPath = Join-Path $configDir "opencode.json"

            function New-OpenCodeModel([object]$Entry) {
                $value = [ordered]@{ name = [string]$Entry.id }
                $limit = [ordered]@{}
                $context = if ($Entry.context_window) { $Entry.context_window } else { $Entry.max_prompt_tokens }
                if ($context) { $limit.context = $context }
                if ($Entry.max_prompt_tokens) { $limit.input = $Entry.max_prompt_tokens }
                if ($Entry.max_output_tokens) { $limit.output = $Entry.max_output_tokens }
                if ($limit.Count -gt 0) { $value.limit = $limit }
                return $value
            }

            function New-OpenCodeProvider([string]$Name, [string]$Package, [object[]]$Entries) {
                $modelMap = [ordered]@{}
                foreach ($entry in $Entries) { $modelMap[[string]$entry.id] = New-OpenCodeModel $entry }
                return [ordered]@{
                    name = $Name
                    package = $Package
                    settings = [ordered]@{ baseURL = "$proxyUrl/v1"; apiKey = $key }
                    models = $modelMap
                }
            }

            $claudeModels = @($script:models.data | Where-Object { $_.id -like "claude-*" })
            $gptModels = @($script:models.data | Where-Object { $_.id -like "gpt-*" -or $_.id -like "*codex*" })
            $providers = [ordered]@{
                "copilot-proxy" = New-OpenCodeProvider "Copilot Proxy (Chat Completions)" "@opencode/ai/providers/openai-compatible" @($script:models.data)
            }
            if ($claudeModels.Count -gt 0) {
                $providers["copilot-proxy-anthropic"] = New-OpenCodeProvider "Copilot Proxy (Anthropic)" "@opencode/ai/providers/anthropic-compatible" $claudeModels
            }
            if ($gptModels.Count -gt 0) {
                $providers["copilot-proxy-responses"] = New-OpenCodeProvider "Copilot Proxy (Responses)" "@opencode/ai/providers/openai-compatible/responses" $gptModels
            }

            if ($selectedModel -like "claude-*") { $providerId = "copilot-proxy-anthropic" }
            elseif ($selectedModel -like "gpt-*" -or $selectedModel -like "*codex*") { $providerId = "copilot-proxy-responses" }
            else { $providerId = "copilot-proxy" }

            [ordered]@{
                '$schema' = "https://opencode.ai/config.json"
                model = "$providerId/$selectedModel"
                providers = $providers
            } | ConvertTo-Json -Depth 20 | Set-Content -Path $configPath -Encoding UTF8

            Write-Info "OpenCode config: $configPath"
            Write-Info "Starting OpenCode in $((Get-Location).Path)"
            Invoke-Client "opencode" (@("--standalone") + $AgentArgs)
        }
    }
}
finally {
    if ($proxyProcess -and $env:KEEP_PROXY -ne "1") {
        Write-Info "Stopping Copilot Proxy (PID $($proxyProcess.Id))"
        Stop-Process -Id $proxyProcess.Id -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $proxyProcess.Id -ErrorAction SilentlyContinue
    }
    elseif ($proxyProcess) {
        Write-Info "Copilot Proxy keeps running at $proxyUrl (PID $($proxyProcess.Id)). Log: $logPath"
    }
}
