#!/usr/bin/env bash
# Start phase for mkOnTagUpdatingGitBasedBuildAndDeployServices.
#
# Runs from the service directory (~/screen-runs/<serviceName>) inside this repos #service devShell,
# after the deploy loop copied Server/bin/Release into place. It only starts the deployed artifacts,
# it does not build anything.
#
# Local state stays next to the server assembly and is not part of the build output, so the artifact
# copy never overwrites it:
#   Server/bin/Release/net8.0/config.json         orchestrator configuration
#   Server/bin/Release/net8.0/config_backup.json  its rolling backup
#
# The working directory is the assembly directory, which is also the content root: the server serves
# the frontend from ../Frontend/dist relative to it. It binds PORT (default 7778).
set -euo pipefail

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" &>/dev/null && pwd)
cd "$SCRIPT_DIR/Server/bin/Release/net8.0"

exec dotnet Server.dll
