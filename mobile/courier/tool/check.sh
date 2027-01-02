#!/usr/bin/env bash
# The app's own checks, the same ones CI runs: formatting, static analysis and every test.
#   tool/check.sh         all of them
#   tool/check.sh tests   only the tests
# A skipped test fails, like a test that did not pass.
set -euo pipefail
cd "$(dirname "$0")/.."

flutter pub get --enforce-lockfile
if [ "${1:-all}" = all ]; then
  dart format --output none --set-exit-if-changed .
  flutter analyze --no-pub
fi

results=build/test-results.json
mkdir -p build
rm -f "$results"
flutter test --no-pub --reporter expanded --file-reporter "json:$results"
if grep -q '"type":"testDone".*"skipped":true\|"skipped":true.*"type":"testDone"' "$results"; then
  echo "A test was skipped; every test must run and pass." >&2
  exit 1
fi
if ! grep -q '"type":"testDone"' "$results"; then
  echo "No test ran." >&2
  exit 1
fi
