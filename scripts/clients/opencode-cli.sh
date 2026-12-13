#!/usr/bin/env bash
# Starts OpenCode against Copilot Proxy, using any model available through GitHub Copilot,
# with the current directory as workspace.
#
# Usage: scripts/clients/opencode-cli.sh [model] [opencode arguments...]
#   scripts/clients/opencode-cli.sh claude-sonnet-5
#   scripts/clients/opencode-cli.sh gpt-5.3-codex
#
# All proxy models are registered under three providers, so /models can switch between them:
#   copilot-proxy-anthropic  Claude models via the Anthropic Messages API
#   copilot-proxy-responses  GPT models via the OpenAI Responses API
#   copilot-proxy            every model via OpenAI Chat Completions
# OpenCode config and state live in scripts/clients/.agents/opencode (XDG directories), so ~/.config is untouched.

source "$(dirname "${BASH_SOURCE[0]}")/helpers/copilot-proxy-common.sh"

cp_require_basics
cp_require opencode "Install OpenCode: https://opencode.ai/docs"

model_argument=""
if [ "$#" -gt 0 ] && [ "${1#-}" = "$1" ]; then
    model_argument="$1"
    shift
fi

cp_start_proxy
cp_select_model "$model_argument"
cp_print_model_summary

opencode_root="$CP_STATE_DIR/opencode"
export XDG_CONFIG_HOME="$opencode_root/config"
export XDG_DATA_HOME="$opencode_root/data"
export XDG_STATE_HOME="$opencode_root/state"
export XDG_CACHE_HOME="$opencode_root/cache"
mkdir -p "$XDG_CONFIG_HOME/opencode" "$XDG_DATA_HOME" "$XDG_STATE_HOME" "$XDG_CACHE_HOME"
config_file="$XDG_CONFIG_HOME/opencode/opencode.json"

CP_MODELS_JSON="$CP_MODELS_JSON" python3 - "$CP_URL" "$CP_KEY" "$CP_MODEL" "$config_file" <<'PY'
import json, os, sys

url, key, selected, path = sys.argv[1:5]
models = json.loads(os.environ["CP_MODELS_JSON"]).get("data", [])

def entry(m):
    result = {"name": m["id"]}
    limit = {}
    if m.get("context_window") or m.get("max_prompt_tokens"):
        limit["context"] = m.get("context_window") or m["max_prompt_tokens"]
    if m.get("max_prompt_tokens"):
        limit["input"] = m["max_prompt_tokens"]
    if m.get("max_output_tokens"):
        limit["output"] = m["max_output_tokens"]
    if limit:
        result["limit"] = limit
    return result

def provider(name, package, predicate):
    return {
        "name": name,
        "package": package,
        "settings": {"baseURL": f"{url}/v1", "apiKey": key},
        "models": {m["id"]: entry(m) for m in models if predicate(m["id"])},
    }

is_claude = lambda i: i.startswith("claude-")
is_gpt = lambda i: i.startswith("gpt-") or "codex" in i
providers = {
    "copilot-proxy": provider("Copilot Proxy (Chat Completions)", "@opencode/ai/providers/openai-compatible", lambda i: True),
    "copilot-proxy-anthropic": provider("Copilot Proxy (Anthropic)", "@opencode/ai/providers/anthropic-compatible", is_claude),
    "copilot-proxy-responses": provider("Copilot Proxy (Responses)", "@opencode/ai/providers/openai-compatible/responses", is_gpt),
}
providers = {k: v for k, v in providers.items() if v["models"]}

default_provider = "copilot-proxy-anthropic" if is_claude(selected) else "copilot-proxy-responses" if is_gpt(selected) else "copilot-proxy"
with open(path, "w") as f:
    json.dump({
        "$schema": "https://opencode.ai/config.json",
        "model": f"{default_provider}/{selected}",
        "providers": providers,
    }, f, indent=2)
PY

cp_info "OpenCode config: $config_file"
cp_info "Starting OpenCode in $PWD"
# A private server picks up the isolated config; the shared background service would not.
opencode --standalone "$@"
