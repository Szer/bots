#!/usr/bin/env bash
set -euo pipefail
echo "[gather-product-data.sh] DEPRECATED shim — forwarding to scripts/gather/product.sh coupon. Call scripts/gather/product.sh <bot> directly instead." >&2
exec "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/gather/product.sh" "${1:-coupon}"
