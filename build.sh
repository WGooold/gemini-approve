#!/bin/sh
# 编译 gemini-approve。产物在 dist/，ad-hoc 签名（可用 CODESIGN_IDENTITY 覆盖）。
set -eu
cd "$(dirname "$0")"

IDENTITY="${CODESIGN_IDENTITY:--}"

mkdir -p dist
swiftc -swift-version 5 -O gemini-approve.swift -o dist/gemini-approve
codesign --force --identifier com.geminiapprove.agent -s "$IDENTITY" dist/gemini-approve >/dev/null 2>&1 \
  || codesign --force --identifier com.geminiapprove.agent -s - dist/gemini-approve

echo "built: $(pwd)/dist/gemini-approve"
codesign -dv dist/gemini-approve 2>&1 | grep -E "Identifier|Authority|Signature" | sed 's/^/  /'
