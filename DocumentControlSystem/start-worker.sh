#!/usr/bin/env bash
set -e

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR/src/DocumentControl.Worker"

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_ENVIRONMENT="${DOTNET_ENVIRONMENT:-Production}"

echo "========================================================"
echo "  Starting DocumentControl Worker Engine..."
echo "========================================================"

dotnet run -c Release --no-launch-profile
