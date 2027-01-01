#!/usr/bin/env bash
# Signs the installer of the Windows client for its self-update: sign-installer.sh <folder>
# Needs CLIENT_SIGNING_KEY (minisign secret key without password) and BUILD (the client's ARCHIEVE_BUILD).
# Runs from the root of the repository, for client/Cargo.toml and client/update.pub.
set -euo pipefail

folder="$1"
if [ -z "${CLIENT_SIGNING_KEY:-}" ]; then
  echo "::error title=Signing::The secret CLIENT_SIGNING_KEY of the environment client-signing is empty."
  exit 1
fi
if ! [[ "${BUILD:-}" =~ ^[0-9]+$ ]]; then
  echo "::error title=Signing::BUILD is not a build number."
  exit 1
fi

shopt -s nullglob
installers=("$folder"/*-setup.exe)
if [ "${#installers[@]}" != 1 ]; then
  echo "::error title=Signing::Expected one installer in $folder, found ${#installers[@]}."
  exit 1
fi
installer="${installers[0]}"
version="$(grep -m1 -oP '^version = "\K[^"]+' client/Cargo.toml)"

key="$(umask 077 && mktemp "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/client-key.XXXXXX")"
trap 'rm -f "$key"' EXIT
printf '%s\n' "$CLIENT_SIGNING_KEY" > "$key"
unset CLIENT_SIGNING_KEY

# No input, so a key with a password fails instead of waiting for it.
minisign -S -s "$key" -m "$installer" -x "$installer.minisig" \
  -t "archieve-client target:windows-x86_64 version:$version build:$BUILD" < /dev/null

# The clients only take what fits their public key, so a wrong secret key must fail here.
if ! minisign -V -p client/update.pub -m "$installer" -x "$installer.minisig"; then
  rm -f "$installer.minisig"
  echo "::error title=Signing::The signature does not fit client/update.pub."
  exit 1
fi
