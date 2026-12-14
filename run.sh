#!/usr/bin/env sh
# Rebuilds and starts Copilot Proxy in the foreground.
# Usage: ./run.sh [--debug] [--https] [--kill] [--force-login]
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
        *)
            echo "Usage: $0 [--debug] [--https] [--kill] [--force-login]" >&2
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
    exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- --host 127.0.0.1 $HTTPS_ARGUMENT service install
fi

STATE_DIRECTORY="${HOME:?HOME is required}/.copilot-proxy"
mkdir -p "$STATE_DIRECTORY"
chmod 700 "$STATE_DIRECTORY" 2>/dev/null || true
printf '%s\n' "${SAVED_OPTIONS# }" > "$STATE_DIRECTORY/foreground-options"
chmod 600 "$STATE_DIRECTORY/foreground-options" 2>/dev/null || true

exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- --host 127.0.0.1 $HTTPS_ARGUMENT
