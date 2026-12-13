#!/usr/bin/env bash
# Starts Claude Code against Copilot Proxy, using any model available through GitHub Copilot
# (Claude, GPT, Gemini, ...), with the current directory as workspace.
#
# Usage: scripts/clients/claude-code-cli.sh [model] [claude arguments...]
#   scripts/clients/claude-code-cli.sh claude-sonnet-5
#   scripts/clients/claude-code-cli.sh gpt-5.3-codex
#   CLAUDE_FAST_MODEL=gpt-6-luna scripts/clients/claude-code-cli.sh gpt-6.2-sol -p "Explain this repo"
#
# Claude Code state lives in scripts/clients/.agents/claude (CLAUDE_CONFIG_DIR), so ~/.claude is untouched.
# CLAUDE_FAST_MODEL selects the model for background tasks (default: claude-haiku-4.5 if available).

source "$(dirname "${BASH_SOURCE[0]}")/helpers/copilot-proxy-common.sh"

cp_require_basics
cp_require claude "Install Claude Code: https://code.claude.com/docs"

model_argument=""
if [ "$#" -gt 0 ] && [ "${1#-}" = "$1" ]; then
    model_argument="$1"
    shift
fi

cp_start_proxy
cp_select_model "$model_argument"
cp_print_model_summary

fast_model="${CLAUDE_FAST_MODEL:-}"
if [ -z "$fast_model" ]; then
    if cp_has_model claude-haiku-4.5; then fast_model="claude-haiku-4.5"; else fast_model="$CP_MODEL"; fi
fi
cp_has_model "$fast_model" || cp_die "CLAUDE_FAST_MODEL '$fast_model' is not available."

export CLAUDE_CONFIG_DIR="$CP_STATE_DIR/claude"
mkdir -p "$CLAUDE_CONFIG_DIR"
[ -f "$CLAUDE_CONFIG_DIR/.claude.json" ] || printf '{\n  "hasCompletedOnboarding": true\n}\n' >"$CLAUDE_CONFIG_DIR/.claude.json"

unset ANTHROPIC_API_KEY CLAUDE_CODE_USE_BEDROCK CLAUDE_CODE_USE_VERTEX CLAUDE_CODE_USE_FOUNDRY
export ANTHROPIC_BASE_URL="$CP_URL"
export ANTHROPIC_AUTH_TOKEN="$CP_KEY"
export ANTHROPIC_MODEL="$CP_MODEL"
export ANTHROPIC_DEFAULT_OPUS_MODEL="$CP_MODEL"
export ANTHROPIC_DEFAULT_SONNET_MODEL="$CP_MODEL"
export ANTHROPIC_DEFAULT_HAIKU_MODEL="$fast_model"
export DISABLE_TELEMETRY=1
export DISABLE_AUTOUPDATER=1
# Tell Claude Code that this launcher manages provider routing, so managed-settings.json does not override it.
export CLAUDE_CODE_PROVIDER_MANAGED_BY_HOST=1
export CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1

# Claude Code assumes Anthropic's context windows; compact before the Copilot prompt limit is hit.
prompt_limit="$(cp_model_field "$CP_MODEL" max_prompt_tokens)"
if [ -n "$prompt_limit" ] && [ "$prompt_limit" -ge 100000 ]; then
    export CLAUDE_CODE_AUTO_COMPACT_WINDOW="$prompt_limit"
elif [ -n "$prompt_limit" ]; then
    cp_warn "$CP_MODEL accepts only $prompt_limit prompt tokens; Claude Code may exceed it before auto-compacting."
fi

cp_info "Starting Claude Code in $PWD (background model: $fast_model)"
claude "$@"
