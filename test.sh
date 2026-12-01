#!/bin/sh
# Standalone unit tests use synthetic snapshots and never access Gemini or Accessibility.
set -eu
cd "$(dirname "$0")"
OUT=$(mktemp -d "${TMPDIR:-/tmp}/gemini-approve-tests.XXXXXX")
trap 'rm -rf "$OUT"' EXIT
swiftc -swift-version 5 ApprovalMachine.swift InterfaceModel.swift WindowRecovery.swift tests/StateMachineTests.swift -o "$OUT/tests"
"$OUT/tests"
