#!/usr/bin/env bash
set -euo pipefail

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

exec dotnet run \
  --project "$repository_root/benchmarks/AutoRoutingBenchmark/AutoRoutingBenchmark.csproj" \
  --configuration Release \
  -- \
  --repository-root "$repository_root" \
  "$@"
