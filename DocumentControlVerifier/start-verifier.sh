#!/usr/bin/env bash
set -e

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR/src/DocumentControl.Verifier"

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

echo "========================================================"
echo "  Starting DocumentControl Verifier..."
echo "========================================================"

dotnet run --launch-profile "http"
