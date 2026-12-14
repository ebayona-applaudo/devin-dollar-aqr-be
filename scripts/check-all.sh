#!/usr/bin/env bash
set -euo pipefail

cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."

dotnet build AccessQr.sln
dotnet test AccessQr.sln --no-build
scripts/check-rules.sh
scripts/check-rules-selftest.sh
