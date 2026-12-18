#!/usr/bin/env bash
# Sign judy for distribution: Developer ID, the hardened runtime (notarization requires it) and a secure timestamp.
# Replaces the ad-hoc signature. A binary is signed as io.github.nullean.judy; an .app as the bundle
# id its Info.plist gives, its executable with it.
#
#   build/sign-macos.sh <binary or .app> "Developer ID Application: Name (TEAMID)" [keychain]
set -euo pipefail
binary="${1:?usage: build/sign-macos.sh <binary> <identity> [keychain]}"
identity="${2:?usage: build/sign-macos.sh <binary> <identity> [keychain]}"
keychain=()
[ -n "${3:-}" ] && keychain=(--keychain "$3")
identifier=()
case "$binary" in *.app | *.app/) ;; *) identifier=(--identifier io.github.nullean.judy) ;; esac
codesign --force --options runtime --timestamp ${identifier[@]+"${identifier[@]}"} --sign "$identity" \
  ${keychain[@]+"${keychain[@]}"} "$binary"
codesign --verify --strict --verbose=2 "$binary"
echo "sign: $binary signed by $identity"
