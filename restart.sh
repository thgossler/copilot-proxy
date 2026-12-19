#!/usr/bin/env sh
# Stops, rebuilds, and freshly starts Copilot Proxy.
# Usage: ./restart.sh [--debug] [--https] [--auto-routing-config FILE]
# With no arguments, reuses installed-service settings or recovers foreground debug/HTTPS options.

set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
PROJECT="$SCRIPT_DIR/CopilotProxy/CopilotProxy.csproj"
CONFIGURATION="Release"
HTTPS_ARGUMENT=""
EXPLICIT_OPTIONS=0
AUTO_ROUTING_CONFIG=""
export ASPNETCORE_ENVIRONMENT="Production"

while [ "$#" -gt 0 ]; do
    EXPLICIT_OPTIONS=1
    case "$1" in
        --debug)
            CONFIGURATION="Debug"
            export ASPNETCORE_ENVIRONMENT="Development"
            ;;
        --https)
            HTTPS_ARGUMENT="--https"
            ;;
        --auto-routing-config)
            if [ "$#" -lt 2 ]; then
                echo "$1 requires a file path." >&2
                exit 2
            fi
            AUTO_ROUTING_CONFIG="$2"
            shift
            ;;
        --help)
            echo "Usage: $0 [--debug] [--https] [--auto-routing-config FILE]"
            exit 0
            ;;
        *)
            echo "Usage: $0 [--debug] [--https] [--auto-routing-config FILE]" >&2
            exit 2
            ;;
    esac
    shift
done

stop_processes()
{
    processes="$1"
    [ -z "$processes" ] && return 0

    echo "Stopping running Copilot Proxy instances..."
    for process_id in $processes; do
        kill "$process_id" 2>/dev/null || true
    done

    attempts=0
    while [ "$attempts" -lt 50 ]; do
        remaining=""
        for process_id in $processes; do
            if kill -0 "$process_id" 2>/dev/null; then
                remaining="$remaining $process_id"
            fi
        done
        [ -z "$remaining" ] && return 0
        sleep 0.1
        attempts=$((attempts + 1))
    done

    for process_id in $processes; do
        if kill -0 "$process_id" 2>/dev/null; then
            kill -9 "$process_id" 2>/dev/null || true
        fi
    done
}

USER_SERVICE_DIRECTORY="${XDG_CONFIG_HOME:-${HOME:?HOME is required}/.config}"
LINUX_SERVICE="$USER_SERVICE_DIRECTORY/systemd/user/copilot-proxy.service"
MAC_SERVICE="$HOME/Library/LaunchAgents/com.thomasgossler.copilot-proxy.plist"
SERVICE_KIND=""
SERVICE_DEFINITION=""
if [ -f "$LINUX_SERVICE" ]; then
    SERVICE_KIND="linux"
    SERVICE_DEFINITION="$LINUX_SERVICE"
elif [ -f "$MAC_SERVICE" ]; then
    SERVICE_KIND="mac"
    SERVICE_DEFINITION="$MAC_SERVICE"
fi

if [ -n "$SERVICE_KIND" ] && [ "$EXPLICIT_OPTIONS" -eq 0 ] &&
    grep -F -q '/Debug/' "$SERVICE_DEFINITION"; then
    CONFIGURATION="Debug"
    export ASPNETCORE_ENVIRONMENT="Development"
fi

if [ -n "$SERVICE_KIND" ]; then
    echo "Stopping the installed Copilot Proxy service..."
    if [ "$SERVICE_KIND" = "mac" ]; then
        launchctl unload "$SERVICE_DEFINITION" 2>/dev/null || true
    else
        systemctl --user stop copilot-proxy 2>/dev/null || true
    fi

    stray_processes=$(ps -axww -o pid= -o command= | awk '
        index($0, "CopilotProxy.dll") || $0 ~ /(^|[ \/])CopilotProxy([[:space:]]|$)/ { print $1 }
    ' || true)
    stop_processes "$stray_processes"

    dotnet build "$PROJECT" --configuration "$CONFIGURATION" --nologo
    if [ "$EXPLICIT_OPTIONS" -eq 1 ]; then
        if [ -n "$AUTO_ROUTING_CONFIG" ]; then
            dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- \
                --host 127.0.0.1 $HTTPS_ARGUMENT --auto-routing-config "$AUTO_ROUTING_CONFIG" \
                service install --preserve-service-config
        else
            dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- \
                --host 127.0.0.1 $HTTPS_ARGUMENT service install --preserve-service-config
        fi
    elif [ "$SERVICE_KIND" = "mac" ]; then
        launchctl load -w "$SERVICE_DEFINITION"
        launchctl start com.thomasgossler.copilot-proxy
    else
        systemctl --user start copilot-proxy
    fi
    exit $?
fi

RUNNING_COMMANDS=$(ps -axww -o command= | awk '
    index($0, "CopilotProxy.dll") || $0 ~ /(^|[ \/])CopilotProxy([[:space:]]|$)/
' || true)

if [ "$EXPLICIT_OPTIONS" -eq 0 ]; then
    if [ -n "$RUNNING_COMMANDS" ]; then
        case "$RUNNING_COMMANDS" in
            *'/Debug/'*)
                CONFIGURATION="Debug"
                export ASPNETCORE_ENVIRONMENT="Development"
                ;;
            *'/Release/'*)
                CONFIGURATION="Release"
                export ASPNETCORE_ENVIRONMENT="Production"
                ;;
        esac
        case "$RUNNING_COMMANDS" in
            *' --https '*|*' --https'*) HTTPS_ARGUMENT="--https" ;;
        esac
    elif [ -f "$HOME/.copilot-proxy/foreground-options" ]; then
        SAVED_OPTIONS=$(cat "$HOME/.copilot-proxy/foreground-options")
        case "$SAVED_OPTIONS" in
            *--debug*)
                CONFIGURATION="Debug"
                export ASPNETCORE_ENVIRONMENT="Development"
                ;;
        esac
        case "$SAVED_OPTIONS" in
            *--https*) HTTPS_ARGUMENT="--https" ;;
        esac
    fi
fi

PROCESS_IDS=$(ps -axww -o pid= -o command= | awk '
    index($0, "CopilotProxy.dll") || $0 ~ /(^|[ \/])CopilotProxy([[:space:]]|$)/ { print $1 }
' || true)

stop_processes "$PROCESS_IDS"

dotnet build "$PROJECT" --configuration "$CONFIGURATION" --nologo

SAVED_OPTIONS=""
if [ "$CONFIGURATION" = "Debug" ]; then
    SAVED_OPTIONS="--debug"
fi
if [ -n "$HTTPS_ARGUMENT" ]; then
    SAVED_OPTIONS="${SAVED_OPTIONS} --https"
fi
mkdir -p "$HOME/.copilot-proxy"
chmod 700 "$HOME/.copilot-proxy" 2>/dev/null || true
printf '%s\n' "${SAVED_OPTIONS# }" > "$HOME/.copilot-proxy/foreground-options"
chmod 600 "$HOME/.copilot-proxy/foreground-options" 2>/dev/null || true

if [ -n "$AUTO_ROUTING_CONFIG" ]; then
    exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- \
        --host 127.0.0.1 $HTTPS_ARGUMENT --auto-routing-config "$AUTO_ROUTING_CONFIG"
fi
exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- \
    --host 127.0.0.1 $HTTPS_ARGUMENT
