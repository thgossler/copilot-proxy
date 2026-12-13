#!/usr/bin/env bash
# Shared helpers for the Copilot Proxy coding-agent test scripts. Source this file; do not run it.
#
# Environment overrides:
#   COPILOT_PROXY_PORT           Proxy port (default 31415)
#   COPILOT_PROXY_ACCESS_KEY     Access key; when set, the proxy enforces it and agents send it
#   COPILOT_PROXY_CONFIGURATION  Build configuration (default Release)
#   COPILOT_PROXY_ARGS           Extra proxy arguments, e.g. "--copilot-native-history false"
#   KEEP_PROXY=1                 Leave a newly started proxy running after the agent exits

set -euo pipefail

CP_SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CP_CLIENTS_DIR="$(cd "$CP_SCRIPT_DIR/.." && pwd)"
CP_REPO_DIR="$(cd "$CP_CLIENTS_DIR/../.." && pwd)"
CP_HOST="127.0.0.1"
CP_PORT="${COPILOT_PROXY_PORT:-31415}"
CP_URL="http://$CP_HOST:$CP_PORT"
CP_KEY="${COPILOT_PROXY_ACCESS_KEY:-copilot-proxy-local}"
CP_CONFIGURATION="${COPILOT_PROXY_CONFIGURATION:-Release}"
CP_STATE_DIR="${COPILOT_PROXY_TEST_STATE_DIR:-$CP_CLIENTS_DIR/.agents}"
CP_LOG="$CP_STATE_DIR/copilot-proxy.log"
CP_PID=""
CP_MODELS_JSON=""

cp_info() { printf '\033[1;34m==>\033[0m %s\n' "$*" >&2; }
cp_warn() { printf '\033[1;33mWarning:\033[0m %s\n' "$*" >&2; }
cp_die() { printf '\033[1;31mError:\033[0m %s\n' "$*" >&2; exit 1; }

cp_require() {
    command -v "$1" >/dev/null 2>&1 || cp_die "'$1' is not installed or not on PATH. $2"
}

cp_require_basics() {
    cp_require dotnet "Install the .NET 11 SDK."
    cp_require curl ""
    cp_require python3 ""
}

cp_cleanup() {
    if [ -n "$CP_PID" ] && [ "${KEEP_PROXY:-0}" != "1" ]; then
        cp_info "Stopping Copilot Proxy (PID $CP_PID)"
        kill "$CP_PID" 2>/dev/null || true
        wait "$CP_PID" 2>/dev/null || true
    elif [ -n "$CP_PID" ]; then
        cp_info "Copilot Proxy keeps running at $CP_URL (PID $CP_PID). Log: $CP_LOG"
    fi
}

cp_start_proxy() {
    mkdir -p "$CP_STATE_DIR"
    if curl -fsS -H "Authorization: Bearer $CP_KEY" "$CP_URL/health" >/dev/null 2>&1; then
        cp_info "Reusing running Copilot Proxy at $CP_URL"
        cp_load_models
        return 0
    fi

    cp_info "Building Copilot Proxy ($CP_CONFIGURATION)"
    dotnet build "$CP_REPO_DIR/CopilotProxy/CopilotProxy.csproj" --configuration "$CP_CONFIGURATION" --nologo -v q >/dev/null \
        || cp_die "Build failed. Run: dotnet build CopilotProxy/CopilotProxy.csproj -c $CP_CONFIGURATION"

    local executable
    executable="$(ls -d "$CP_REPO_DIR"/CopilotProxy/bin/"$CP_CONFIGURATION"/net*/CopilotProxy 2>/dev/null | head -n 1)"
    [ -x "$executable" ] || cp_die "Proxy executable not found under CopilotProxy/bin/$CP_CONFIGURATION."

    cp_info "Starting Copilot Proxy at $CP_URL (log: $CP_LOG)"
    # shellcheck disable=SC2086 # COPILOT_PROXY_ARGS is intentionally word-split.
    ASPNETCORE_ENVIRONMENT=Production nohup "$executable" --host "$CP_HOST" --port "$CP_PORT" ${COPILOT_PROXY_ARGS:-} \
        >"$CP_LOG" 2>&1 &
    CP_PID=$!
    trap cp_cleanup EXIT

    local attempt
    for attempt in $(seq 1 60); do
        if curl -fsS -H "Authorization: Bearer $CP_KEY" "$CP_URL/health" >/dev/null 2>&1; then
            cp_load_models
            return 0
        fi
        if ! kill -0 "$CP_PID" 2>/dev/null; then
            tail -n 30 "$CP_LOG" >&2 || true
            CP_PID=""
            cp_die "Copilot Proxy exited during startup. If it is not logged in, run: dotnet run --project CopilotProxy -- login"
        fi
        sleep 1
    done
    cp_die "Copilot Proxy did not become healthy within 60 seconds. See $CP_LOG"
}

cp_load_models() {
    CP_MODELS_JSON="$(curl -fsS -H "Authorization: Bearer $CP_KEY" "$CP_URL/v1/models")" \
        || cp_die "Could not list models from $CP_URL/v1/models. See $CP_LOG"
}

# Prints one field of a model from /v1/models (empty when unknown).
cp_model_field() {
    CP_MODELS_JSON="$CP_MODELS_JSON" python3 - "$1" "$2" <<'PY'
import json, os, sys
model, field = sys.argv[1], sys.argv[2]
for m in json.loads(os.environ["CP_MODELS_JSON"]).get("data", []):
    if m.get("id") == model:
        value = m.get(field)
        print("" if value is None else value)
        break
PY
}

cp_model_ids() {
    CP_MODELS_JSON="$CP_MODELS_JSON" python3 -c '
import json, os
for m in json.loads(os.environ["CP_MODELS_JSON"]).get("data", []):
    print(m["id"])'
}

cp_has_model() {
    cp_model_ids | grep -qx -- "$1"
}

# Resolves the model: uses $1 when given, otherwise prompts with a numbered menu.
cp_select_model() {
    local requested="${1:-}"
    if [ -n "$requested" ]; then
        cp_has_model "$requested" || cp_die "Model '$requested' is not available. Available: $(cp_model_ids | tr '\n' ' ')"
        CP_MODEL="$requested"
        return 0
    fi

    local ids
    ids="$(cp_model_ids)"
    [ -n "$ids" ] || cp_die "Copilot Proxy returned no models."
    if [ ! -t 0 ]; then
        CP_MODEL="$(printf '%s\n' "$ids" | head -n 1)"
        cp_info "No model given; using $CP_MODEL"
        return 0
    fi

    printf 'Select a model:\n' >&2
    local choice
    PS3="Model number: "
    # shellcheck disable=SC2086 # One model id per word.
    select choice in $ids; do
        if [ -n "$choice" ]; then
            CP_MODEL="$choice"
            break
        fi
    done
    [ -n "${CP_MODEL:-}" ] || cp_die "No model selected."
}

cp_print_model_summary() {
    cp_info "Model: $CP_MODEL (context: $(cp_model_field "$CP_MODEL" context_window) tokens, prompt: $(cp_model_field "$CP_MODEL" max_prompt_tokens), output: $(cp_model_field "$CP_MODEL" max_output_tokens))"
}
