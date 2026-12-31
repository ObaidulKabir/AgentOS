#!/usr/bin/env bash
# Verifies a built Agent OS server image on an internal-only Docker network (zero internet access,
# connectivity only to PostgreSQL): non-root user, idempotent one-shot migrate, health endpoints,
# and recorded sample completion (AOS-REQ-RELEASE-CHANNELS AC-3, AC-4, AC-5).
#
# Usage: scripts/release/verify-image-offline.sh <image-ref>
set -euo pipefail

IMAGE_REF="${1:?server image reference required}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SMOKE_DIR="$REPO_ROOT/infra/smoke"
NET_NAME="agentos-release-verify-$$"
PG_NAME="agentos-release-pg-$$"
API_NAME="agentos-release-api-$$"
PG_PASS="verify-offline-only"

cleanup() {
  docker rm -f "$API_NAME" "$PG_NAME" >/dev/null 2>&1 || true
  docker network rm "$NET_NAME" >/dev/null 2>&1 || true
}
trap cleanup EXIT

# 1. Confirm non-root user.
RUNTIME_UID="$(docker run --rm --entrypoint id "$IMAGE_REF" -u)"
if [[ "$RUNTIME_UID" == "0" ]]; then
  echo "verify-image-offline: image ran as root (UID 0)" >&2
  exit 1
fi
echo "verify-image-offline: confirmed non-root UID $RUNTIME_UID."

# 2. Create an internal-only network (no default route / no internet access).
docker network create --internal "$NET_NAME" >/dev/null

# 3. Start PostgreSQL 18 on the internal network.
docker run -d --name "$PG_NAME" --network "$NET_NAME" \
  -e "POSTGRES_PASSWORD=$PG_PASS" \
  -e "POSTGRES_DB=agentos" \
  postgres:18-alpine >/dev/null

# Ask over TCP: on first start the image runs a temporary server that answers on the socket only,
# so a socket check can pass before the network does and the migration then cannot connect.
PG_READY=false
for _ in $(seq 1 60); do
  if docker exec "$PG_NAME" pg_isready -h 127.0.0.1 -U postgres -d agentos >/dev/null 2>&1; then
    PG_READY=true
    break
  fi
  sleep 1
done
if [[ "$PG_READY" != "true" ]]; then
  echo "verify-image-offline: PostgreSQL did not accept connections in time" >&2
  docker logs "$PG_NAME" >&2 || true
  exit 1
fi

CONN="Host=$PG_NAME;Port=5432;Username=postgres;Password=$PG_PASS;Database=agentos"

# 4. Run one-shot migrate twice and assert idempotency.
docker run --rm --network "$NET_NAME" -e "AGENTOS_POSTGRES=$CONN" "$IMAGE_REF" migrate
docker run --rm --network "$NET_NAME" -e "AGENTOS_POSTGRES=$CONN" "$IMAGE_REF" migrate
echo "verify-image-offline: migrate succeeded twice."

# 5. Start the API on the internal network hosting the smoke sample with recorded answers.
docker run -d --name "$API_NAME" --network "$NET_NAME" \
  -v "$SMOKE_DIR:/smoke:ro" \
  -e "AGENTOS_POSTGRES=$CONN" \
  -e "AGENTOS_AUTH=local-headers" \
  -e "AGENTOS_APP=/smoke/summarize.aol" \
  -e "AGENTOS_OFFERING=pinned-1" \
  -e "AGENTOS_RECORDING=/smoke/pinned.txt" \
  "$IMAGE_REF" --urls http://127.0.0.1:8080 >/dev/null

# 6. Run infra/smoke/smoke.sh sharing the API's loopback namespace.
docker run --rm --network "container:$API_NAME" \
  -v "$SMOKE_DIR:/smoke:ro" \
  --entrypoint /bin/sh \
  curlimages/curl:8.11.1 /smoke/smoke.sh

echo "verify-image-offline: server image verified offline."
