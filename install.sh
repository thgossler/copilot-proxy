#!/usr/bin/env sh
# Installs Copilot Proxy as the current user's OS-managed background service, or removes it.
# Usage: ./install.sh [--debug] [--https] [--kill] [--force-login]
#        ./install.sh --remove
# --remove must be used alone; all other options are forwarded to run.sh --install-service.

set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
PROJECT="$SCRIPT_DIR/CopilotProxy/CopilotProxy.csproj"
REMOVE=0
INSTALL_OPTIONS=0

for argument in "$@"; do
    case "$argument" in
        --remove)
            REMOVE=1
            ;;
        --debug|--https|--kill|--force-login)
            INSTALL_OPTIONS=1
            ;;
        --help)
            echo "Usage: $0 [--debug] [--https] [--kill] [--force-login]"
            echo "       $0 --remove"
            exit 0
            ;;
        *)
            echo "Usage: $0 [--debug] [--https] [--kill] [--force-login]" >&2
            echo "       $0 --remove" >&2
            exit 2
            ;;
    esac
done

if [ "$REMOVE" -eq 1 ]; then
    if [ "$INSTALL_OPTIONS" -ne 0 ] || [ "$#" -ne 1 ]; then
        echo "--remove cannot be combined with install options." >&2
        exit 2
    fi

    exec dotnet run --project "$PROJECT" --configuration Release --no-build --no-launch-profile -- service uninstall
fi

exec "$SCRIPT_DIR/run.sh" --install-service "$@"
