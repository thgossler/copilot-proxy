#!/usr/bin/env sh

set -eu

for argument in "$@"; do
    case "$argument" in
        --debug|--https)
            ;;
        --help)
            echo "Usage: $0 [--debug] [--https]"
            exit 0
            ;;
        *)
            echo "Usage: $0 [--debug] [--https]" >&2
            exit 2
            ;;
    esac
done

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
exec "$SCRIPT_DIR/run.sh" --install-service "$@"
