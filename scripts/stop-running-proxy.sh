#!/usr/bin/env sh
# Stops matching Copilot Proxy processes after prompting, unless forced.
# Usage: ./scripts/stop-running-proxy.sh [--prompt|--kill]
# --prompt asks before stopping; --kill stops immediately. Exits 0 when no process is running.

set -eu

MODE="prompt"
while [ "$#" -gt 0 ]; do
    case "$1" in
        --prompt)
            MODE="prompt"
            ;;
        --kill|--force)
            MODE="force"
            ;;
        --help)
            echo "Usage: $0 [--prompt|--kill]"
            exit 0
            ;;
        *)
            echo "Usage: $0 [--prompt|--kill]" >&2
            exit 2
            ;;
    esac
    shift
done

find_processes()
{
    ps -axww -o pid= -o comm= -o args= | awk '
        $2 == "CopilotProxy" { print $1; next }
        $2 == "dotnet" && index($0, "CopilotProxy.dll") { print $1 }
    '
}

process_ids=$(find_processes)
[ -z "$process_ids" ] && exit 0

echo "Copilot Proxy is already running (PID $(printf '%s' "$process_ids" | paste -sd, -))." >&2
if [ "$MODE" = "prompt" ]; then
    if [ ! -t 0 ]; then
        echo "No interactive terminal is available. Re-run with --kill." >&2
        exit 1
    fi

    printf 'Stop the running instance before rebuilding? [y/N] ' >&2
    IFS= read -r answer || answer=""
    case "$answer" in
        y|Y|yes|YES|Yes) ;;
        *)
            echo "Build cancelled; the running Copilot Proxy was left unchanged." >&2
            exit 1
            ;;
    esac
fi

if [ -f "${HOME:?HOME is required}/Library/LaunchAgents/com.thomasgossler.copilot-proxy.plist" ]; then
    launchctl unload "$HOME/Library/LaunchAgents/com.thomasgossler.copilot-proxy.plist" 2>/dev/null || true
elif [ -f "${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user/copilot-proxy.service" ]; then
    systemctl --user stop copilot-proxy 2>/dev/null || true
fi

for process_id in $process_ids; do
    kill "$process_id" 2>/dev/null || true
done

attempts=0
while [ "$attempts" -lt 100 ]; do
    remaining=""
    for process_id in $process_ids; do
        if kill -0 "$process_id" 2>/dev/null; then
            remaining="$remaining $process_id"
        fi
    done
    [ -z "$remaining" ] && break
    sleep 0.1
    attempts=$((attempts + 1))
done

for process_id in $process_ids; do
    if kill -0 "$process_id" 2>/dev/null; then
        kill -9 "$process_id" 2>/dev/null || true
    fi
done

remaining=$(find_processes)
if [ -n "$remaining" ]; then
    echo "Copilot Proxy processes did not stop within 10 seconds. Stop them manually and retry." >&2
    exit 1
fi

echo "Stopped Copilot Proxy." >&2
