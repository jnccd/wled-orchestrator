#!/usr/bin/env bash
# Build phase for mkOnTagUpdatingGitBasedBuildAndDeployServices.
#
# Runs in the updater checkout (nix develop .#service -c bash build_service.sh). It produces the
# artifact directory Server/bin/Release, which the deploy loop copies into the service directory and
# start_service_artifacts.sh starts from there.
#
# The artifact keeps the layout the app expects:
#   Server/bin/Release/net8.0/        build output + config.json / config_backup.json
#   Server/bin/Release/Frontend/dist/ vite output
# The server serves the SPA from <content root>/../Frontend/dist (see RegisterStaticFiles.cs), so with
# the working directory at net8.0 the frontend has to sit one level above it.
#
# Nothing is deleted here: the deployed copy lives in the service directory and its config.json is
# not part of the build output, so the artifact overlay never touches it.
set -euo pipefail

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" &>/dev/null && pwd)
cd "$SCRIPT_DIR"

# Release builds the frontend too (BuildFrontend target in Server/Server.csproj).
dotnet build Server/Server.csproj -c Release --nologo

# Expose the vite output where the server looks for it, relative to net8.0. Copy the contents, so a
# repeated build does not nest a second dist directory.
mkdir -p Server/bin/Release/Frontend/dist
cp -a Frontend/dist/. Server/bin/Release/Frontend/dist/

echo "Build finished: $(find Server/bin/Release/net8.0 -type f | wc -l) files in Server/bin/Release/net8.0"
