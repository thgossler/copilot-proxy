#!/usr/bin/env bash
# Starts GitHub Copilot CLI in offline BYOK mode against Copilot Proxy, using any model available
# through GitHub Copilot, with the current directory as workspace.
#
# Usage: scripts/clients/github-copilot-cli.sh [model] [copilot arguments...]
#   scripts/clients/github-copilot-cli.sh claude-sonnet-5
#   scripts/clients/github-copilot-cli.sh gpt-5.3-codex
#
# Claude models use the proxy's Anthropic Messages API, GPT models the Responses API, and other
# models Chat Completions. Override with COPILOT_PROVIDER_TYPE / COPILOT_PROVIDER_WIRE_API.
# Copilot CLI state lives in scripts/clients/.agents/copilot-cli (COPILOT_HOME), so ~/.copilot is untouched.

source "$(dirname "${BASH_SOURCE[0]}")/helpers/copilot-proxy-common.sh"

cp_require_basics
cp_require copilot "Install GitHub Copilot CLI: https://github.com/github/copilot-cli"

model_argument=""
if [ "$#" -gt 0 ] && [ "${1#-}" = "$1" ]; then
    model_argument="$1"
    shift
fi

cp_start_proxy
cp_select_model "$model_argument"
cp_print_model_summary

case "$CP_MODEL" in
    claude-*) default_type="anthropic"; default_wire="" ;;
    gpt-*|*codex*) default_type="openai"; default_wire="responses" ;;
    *) default_type="openai"; default_wire="completions" ;;
esac
provider_type="${COPILOT_PROVIDER_TYPE:-$default_type}"
wire_api="${COPILOT_PROVIDER_WIRE_API:-$default_wire}"

export COPILOT_HOME="$CP_STATE_DIR/copilot-cli"
mkdir -p "$COPILOT_HOME"
export COPILOT_OFFLINE=true
export COPILOT_PROVIDER_TYPE="$provider_type"
if [ "$provider_type" = "anthropic" ]; then
    export COPILOT_PROVIDER_BASE_URL="$CP_URL"
    unset COPILOT_PROVIDER_WIRE_API
else
    export COPILOT_PROVIDER_BASE_URL="$CP_URL/v1"
    export COPILOT_PROVIDER_WIRE_API="$wire_api"
fi
unset COPILOT_PROVIDER_BEARER_TOKEN COPILOT_PROVIDER_API_KEY_COMMAND
export COPILOT_PROVIDER_API_KEY="$CP_KEY"
export COPILOT_MODEL="$CP_MODEL"

prompt_limit="$(cp_model_field "$CP_MODEL" max_prompt_tokens)"
output_limit="$(cp_model_field "$CP_MODEL" max_output_tokens)"
if [ -n "$prompt_limit" ]; then export COPILOT_PROVIDER_MAX_PROMPT_TOKENS="$prompt_limit"; fi
if [ -n "$output_limit" ]; then export COPILOT_PROVIDER_MAX_OUTPUT_TOKENS="$output_limit"; fi

cp_info "Starting Copilot CLI in $PWD (provider: $provider_type${COPILOT_PROVIDER_WIRE_API:+, wire API: $COPILOT_PROVIDER_WIRE_API})"
copilot "$@"
