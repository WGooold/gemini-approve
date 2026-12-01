#!/bin/sh
# 安装并启动 LaunchAgent（登录自启 + 崩溃自动拉起）。
set -eu
cd "$(dirname "$0")"

LABEL=com.geminiapprove.agent
DATA_DIR="$HOME/.local/share/gemini-approve"
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
LOG="$HOME/Library/Logs/gemini-approve.log"

[ "$(uname -s)" = "Darwin" ] || { echo "只支持 macOS" >&2; exit 1; }
[ "$(uname -m)" = "arm64" ] || { echo "只支持 Apple Silicon（arm64）" >&2; exit 1; }

# --prebuilt：用同目录下已编译好的 gemini-approve，不需要 Xcode Command Line Tools
if [ "${1:-}" = "--prebuilt" ]; then
  SRC=./gemini-approve
  [ -x "$SRC" ] || { echo "同目录下没有可执行的 gemini-approve" >&2; exit 1; }
else
  command -v swiftc >/dev/null || { echo "缺少 Xcode Command Line Tools：xcode-select --install" >&2; exit 1; }
  ./build.sh
  SRC=dist/gemini-approve
fi

mkdir -p "$DATA_DIR" "$(dirname "$PLIST")" "$(dirname "$LOG")"
cp "$SRC" "$DATA_DIR/gemini-approve"
xattr -d com.apple.quarantine "$DATA_DIR/gemini-approve" 2>/dev/null || true
# 已有配置不覆盖，保留用户改过的文案/时延
[ -f "$DATA_DIR/config.json" ] || cp config.json "$DATA_DIR/config.json"

cat > "$PLIST" <<PLIST_EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$LABEL</string>
  <key>ProgramArguments</key>
  <array>
    <string>$DATA_DIR/gemini-approve</string>
    <string>observe</string>
  </array>
  <key>EnvironmentVariables</key>
  <dict>
    <key>GEMINI_APPROVE_LOG</key><string>$LOG</string>
  </dict>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
  <key>ThrottleInterval</key><integer>30</integer>
  <key>ProcessType</key><string>Interactive</string>
  <key>StandardOutPath</key><string>$LOG</string>
  <key>StandardErrorPath</key><string>$LOG</string>
</dict>
</plist>
PLIST_EOF

launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
launchctl bootstrap "gui/$(id -u)" "$PLIST"

cat <<MSG

已安装并加载 LaunchAgent：$LABEL
  程序  $DATA_DIR/gemini-approve
  配置  $DATA_DIR/config.json
  日志  $LOG

还有一步必须手动做（macOS 不允许程序化授权）：
  系统设置 > 隐私与安全性 > 辅助功能 > 添加「辅助功能」
  选 $DATA_DIR/gemini-approve
（加完不用重启，脚本会自己继续。日志出现「observe 启动」即就绪。）

看状态：tail -f "$LOG"
MSG

open "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility" 2>/dev/null || true
