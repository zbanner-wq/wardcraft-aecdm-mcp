#!/usr/bin/env bash
# Update routine for the Wardcraft AECDM MCP server.
# Pulls Autodesk's upstream changes into our branch, pushes to the fork,
# and rebuilds. Run from anywhere: ./update-mcp.sh
set -euo pipefail
cd "$(dirname "$0")"

BRANCH="$(git rev-parse --abbrev-ref HEAD)"
echo "==> Branch: $BRANCH"

echo "==> Fetching upstream (autodesk-platform-services)..."
git fetch upstream

echo "==> Merging upstream/main into $BRANCH..."
git merge upstream/main --no-edit

echo "==> Pushing to fork (origin)..."
git push origin "$BRANCH"

echo "==> Building..."
dotnet build mcp-server-aecdm

echo ""
echo "Done. Restart Claude session to load changes."
