#!/usr/bin/env bash
# Run from the package output directory on Linux, macOS or Git Bash for Windows.
set -euo pipefail

test "$(git rev-parse HEAD)" = "$SOURCE_SHA"
printf '%s\n' "$SOURCE_SHA" > COMMIT.txt
if command -v sha256sum >/dev/null; then
  sha256sum ./* > SHA256SUMS.txt
else
  shasum -a 256 ./* > SHA256SUMS.txt
fi
{
  echo "### $ARTIFACT · $VERSION · $SOURCE_SHA"
  echo 'Unpack this lab artifact before uploading its contents to the control panel.'
  echo '~~~'
  cat SHA256SUMS.txt
  echo '~~~'
} >> "$GITHUB_STEP_SUMMARY"
