#!/usr/bin/env bash
set -euo pipefail

sk=$(cd "$(dirname "$1")" && pwd)/$(basename "$1")
mcp=$(cd "$(dirname "$2")" && pwd)/$(basename "$2")
run_prefix="${3:-}"

run() {
    if [ -n "$run_prefix" ]; then
        # shellcheck disable=SC2086
        $run_prefix "$@"
    else
        "$@"
    fi
}

run "$sk" --version
run "$sk" --help >/dev/null
run "$mcp" --version
run "$mcp" --help >/dev/null

root=$(mktemp -d)
trap 'rm -rf "$root"' EXIT
# The current lock format is v3; write a valid universal lock so `list`
# finds the smoke package on every host platform.
cat > "$root/seiko.lock" <<'JSON'
{
  "schemaVersion": 3,
  "direct": ["smoke"],
  "sei": [
    {
      "name": "smoke",
      "version": "1.0.0",
      "source": "official",
      "artifacts": [
        { "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
      ]
    }
  ]
}
JSON
out=$(cd "$root" && printf '%s\n' \
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}' \
    '{"jsonrpc":"2.0","id":2,"method":"tools/list"}' \
    '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list","arguments":{}}}' \
    | run "$mcp" --allow-mutations)
printf '%s\n' "$out" | grep -q '"name":"seiko-mcp"'
printf '%s\n' "$out" | grep -q '"rollback"'
printf '%s\n' "$out" | grep -q 'smoke'
