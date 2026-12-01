#!/bin/sh
# Compile and verify the signature before replacing the previous artifact.
set -eu
cd "$(dirname "$0")"

IDENTITY="${CODESIGN_IDENTITY:--}"
mkdir -p dist
OUT=$(mktemp -d dist/.build.XXXXXX)
trap 'rm -rf "$OUT"' EXIT
swiftc -swift-version 5 -target arm64-apple-macosx15.0 -O \
  ApprovalMachine.swift InterfaceModel.swift WindowRecovery.swift Accessibility.swift gemini-approve.swift -o "$OUT/gemini-approve"
codesign --force --identifier com.geminiapprove.agent -s "$IDENTITY" "$OUT/gemini-approve"
codesign --verify --strict "$OUT/gemini-approve"
mv -f "$OUT/gemini-approve" dist/gemini-approve
echo "built: $(pwd)/dist/gemini-approve"
