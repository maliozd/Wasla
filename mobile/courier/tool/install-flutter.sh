#!/usr/bin/env bash
# Installs the Flutter version this app is built with into the folder given, for the CI jobs on Linux and macOS.
# The version is pinned by its commit: a tag that somebody moved is refused. Change it here and in pubspec.yaml.
set -euo pipefail

version=3.47.7
commit=abaf9c523780a608bd46686fd5e53740a07077f8
target=${1:?the folder to install Flutter into}

git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$version" https://github.com/flutter/flutter.git "$target"
actual=$(git -C "$target" rev-parse HEAD)
if [ "$actual" != "$commit" ]; then
  echo "::error::Flutter $version is $actual, expected $commit."
  exit 1
fi

"$target/bin/flutter" config --no-analytics >/dev/null
"$target/bin/flutter" --version
if [ -n "${GITHUB_PATH:-}" ]; then echo "$target/bin" >> "$GITHUB_PATH"; fi
