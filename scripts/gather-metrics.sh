#!/usr/bin/env bash
set -euo pipefail
echo "[gather-metrics.sh] DEPRECATED shim — forwarding to scripts/gather/runtime.sh coupon. Call scripts/gather/runtime.sh <bot> directly instead." >&2
exec "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/gather/runtime.sh" "${1:-coupon}"
