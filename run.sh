#!/usr/bin/env sh

set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
PROJECT="$SCRIPT_DIR/CopilotProxy/CopilotProxy.csproj"
ACTION="run"
CONFIGURATION="Release"
HTTPS_ARGUMENT=""
export ASPNETCORE_ENVIRONMENT="Production"

while [ "$#" -gt 0 ]; do
    case "$1" in
        --install-service)
            ACTION="install-service"
            ;;
        --debug)
            CONFIGURATION="Debug"
            export ASPNETCORE_ENVIRONMENT="Development"
            ;;
        --https)
            HTTPS_ARGUMENT="--https"
            ;;
        *)
            echo "Usage: $0 [--debug] [--https]" >&2
            exit 2
            ;;
    esac
    shift
done

dotnet build "$PROJECT" --configuration "$CONFIGURATION" --nologo

if [ "$ACTION" = "install-service" ]; then
    exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- --host 127.0.0.1 $HTTPS_ARGUMENT service install
fi

exec dotnet run --project "$PROJECT" --configuration "$CONFIGURATION" --no-build --no-launch-profile -- --host 127.0.0.1 $HTTPS_ARGUMENT
