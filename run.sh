#!/usr/bin/env sh
# Rebuilds and starts Copilot Proxy in the foreground.
# Usage: ./run.sh [--debug] [--https] [--kill] [--force-login] [--auto-routing-config FILE]
# --kill stops a running proxy without prompting; --force-login runs login --force before startup.
# Internal option: --install-service installs the rebuilt proxy as the OS user service instead.

set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
PROJECT="$SCRIPT_DIR/CopilotProxy/CopilotProxy.csproj"
ACTION="run"
CONFIGURATION="Release"
HTTPS_ARGUMENT=""
SAVED_OPTIONS=""
KILL_ARGUMENT="--prompt"
FORCE_LOGIN=0
AUTO_ROUTING_CONFIG=""
export ASPNETCORE_ENVIRONMENT="Production"

while [ "$#" -gt 0 ]; do
    case "$1" in
        --install-service)
            ACTION="install-service"
            ;;
        --debug)
            CONFIGURATION="Debug"
            SAVED_OPTIONS="${SAVED_OPTIONS} --debug"
            export ASPNETCORE_ENVIRONMENT="Development"
            ;;
        --https)
            HTTPS_ARGUMENT="--https"
            SAVED_OPTIONS="${SAVED_OPTIONS} --https"
            ;;
        --kill)
            KILL_ARGUMENT="--kill"
            ;;
        --force-login)
            FORCE_LOGIN=1
            ;;
        --auto-routing-config)
            if [ "$#" -lt 2 ]; then
                echo "$1 requires a file path." >&2
                exit 2
            fi
            AUTO_ROUTING_CONFIG="$2"
            shift
            ;;
        *)
            echo "Usage: $0 [--debug] [--https] [--kill] [--force-login] [--auto-routing-config FILE]" >&2
            exit 2
            ;;
    esac
    shift
done

"$SCRIPT_DIR/scripts/stop-running-proxy.sh" "$KILL_ARGUMENT"
dotnet build "$PROJECT" --configuration "$CONFIGURATION" --nologo

if [ "$FORCE_LOGIN" -eq 1 ]; then
    dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- login --force
fi

if [ "$ACTION" = "install-service" ]; then
    if [ -n "$AUTO_ROUTING_CONFIG" ]; then
        exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- \
            --host 127.0.0.1 $HTTPS_ARGUMENT --auto-routing-config "$AUTO_ROUTING_CONFIG" \
            service install --preserve-service-config
    fi
    exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- \
        --host 127.0.0.1 $HTTPS_ARGUMENT service install --preserve-service-config
fi

STATE_DIRECTORY="${HOME:?HOME is required}/.copilot-proxy"
mkdir -p "$STATE_DIRECTORY"
chmod 700 "$STATE_DIRECTORY" 2>/dev/null || true
printf '%s\n' "${SAVED_OPTIONS# }" > "$STATE_DIRECTORY/foreground-options"
chmod 600 "$STATE_DIRECTORY/foreground-options" 2>/dev/null || true

if [ -n "$AUTO_ROUTING_CONFIG" ]; then
    exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- \
        --host 127.0.0.1 $HTTPS_ARGUMENT --auto-routing-config "$AUTO_ROUTING_CONFIG"
fi
exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- --host 127.0.0.1 $HTTPS_ARGUMENT
