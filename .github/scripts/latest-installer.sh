#!/usr/bin/env bash
# Puts the newest installer of the Windows client from main into a folder: latest-installer.sh <folder>
# Falls back to the latest release. Without either the folder stays empty, and the web app links to GitHub.
set -euo pipefail

folder="$1"
mkdir -p "$folder"
repo="repos/$GITHUB_REPOSITORY"
zip="$(mktemp)"
trap 'rm -f "$zip"' EXIT

# Runs of pull requests do not count, a fork can call its branch "main" too.
run="$(gh api "$repo/actions/workflows/client.yml/runs?branch=main&status=success&per_page=50" \
  --jq '[.workflow_runs[] | select(.event == "push" or .event == "workflow_dispatch")][0].id // empty')" || run=""
if [ -n "$run" ]; then
  artifact="$(gh api "$repo/actions/runs/$run/artifacts?name=Archieve-Windows" \
    --jq '[.artifacts[] | select(.expired | not)][0].id // empty')" || artifact=""
  if [ -n "$artifact" ] && gh api "$repo/actions/artifacts/$artifact/zip" > "$zip" &&
    unzip -q -o -j "$zip" '*-setup.exe' -d "$folder"; then
    echo "Installer from run $run: $(ls "$folder")"
    exit 0
  fi
fi

if gh release download --repo "$GITHUB_REPOSITORY" --pattern '*-setup.exe' --dir "$folder" --clobber; then
  echo "::warning title=Installer::No build from main is available, so the image gets the installer of the latest release."
  exit 0
fi
echo "::warning title=Installer::No installer is available, the image goes without."
