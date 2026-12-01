#!/bin/sh
# 编译 gemini-approve。产物在 dist/。
# 签名身份优先级：$CODESIGN_IDENTITY > ~/.config/gemini-approve/identity > ad-hoc。
# 用固定证书签名，重编译才不会让「辅助功能」授权失效。
set -eu
cd "$(dirname "$0")"

IDENTITY="${CODESIGN_IDENTITY:-}"
if [ -z "$IDENTITY" ]; then
  IDENTITY=$(cat "${XDG_CONFIG_HOME:-$HOME/.config}/gemini-approve/identity" 2>/dev/null || true)
fi
[ -n "$IDENTITY" ] || IDENTITY=-

mkdir -p dist
swiftc -swift-version 5 -O gemini-approve.swift Accessibility.swift ApprovalMachine.swift \
  InterfaceModel.swift WindowRecovery.swift -o dist/gemini-approve

if ! codesign --force --identifier com.geminiapprove.agent -s "$IDENTITY" dist/gemini-approve >/dev/null 2>&1; then
  [ "$IDENTITY" = "-" ] || echo "警告：证书签名失败，回退 ad-hoc；辅助功能授权需要重新添加" >&2
  codesign --force --identifier com.geminiapprove.agent -s - dist/gemini-approve
fi

echo "built: $(pwd)/dist/gemini-approve"
codesign -dv dist/gemini-approve 2>&1 | grep -E "Identifier|Authority|Signature|TeamIdentifier" | sed 's/^/  /'
