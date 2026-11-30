#!/bin/sh
# 停止并移除 LaunchAgent。加 --purge 连程序与配置一起删掉。
set -eu

LABEL=com.geminiapprove.agent
DATA_DIR="$HOME/.local/share/gemini-approve"
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"

launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
rm -f "$PLIST"
echo "已停止并移除 $LABEL"

if [ "${1:-}" = "--purge" ]; then
  rm -rf "$DATA_DIR"
  echo "已删除 $DATA_DIR（辅助功能列表里的条目请在系统设置里手动移除）"
fi
