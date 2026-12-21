#!/usr/bin/env bash
# Verifies that an aos binary runs a recorded sample to completion with zero outbound network traffic
# (AOS-REQ-RELEASE-CHANNELS AC-5 / AOS-W-RELEASE-WORKFLOW AC-4).
#
# Usage: scripts/release/verify-no-outbound.sh <path-to-aos-binary> <app.aol> <recording.txt>
set -euo pipefail

AOS_BIN="${1:?path to aos binary required}"
APP_FILE="${2:?path to .aol file required}"
REC_FILE="${3:?path to recording file required}"

if [[ ! -x "$AOS_BIN" ]]; then
  echo "verify-no-outbound: binary is not executable: $AOS_BIN" >&2
  exit 1
fi

WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

# 1. Run with strace logging every connect() syscall and assert zero non-loopback IP connections.
if command -v strace >/dev/null 2>&1; then
  TRACE_FILE="$WORK_DIR/connect.trace"
  OUT_FILE="$WORK_DIR/run.out"
  DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  strace -f -e trace=connect -o "$TRACE_FILE" \
    "$AOS_BIN" run --local "$APP_FILE" \
      --offering pinned-1 \
      --input "hello world" \
      --recording "$REC_FILE" >"$OUT_FILE"

  if ! grep -q "Execution.Completed" "$OUT_FILE"; then
    echo "verify-no-outbound: expected Execution.Completed in output" >&2
    cat "$OUT_FILE" >&2
    exit 1
  fi

  # Flag any AF_INET / AF_INET6 connect() whose target is not loopback (127.x.x.x or ::1).
  OUTBOUND="$(grep -E 'sin_addr=inet_addr\(|sin6_addr=' "$TRACE_FILE" \
    | grep -vE 'inet_addr\("127\.|sin6_addr=inet_pton\(AF_INET6, "::1"' || true)"
  if [[ -n "$OUTBOUND" ]]; then
    echo "verify-no-outbound: unexpected outbound network connections detected:" >&2
    echo "$OUTBOUND" >&2
    exit 1
  fi
  echo "verify-no-outbound: strace confirmed 0 non-loopback outbound connections."
else
  echo "verify-no-outbound: strace not installed; skipping syscall trace check."
fi

# 2. Run inside a container with --network none to prove offline execution needs zero network access.
if command -v docker >/dev/null 2>&1; then
  AOS_DIR="$(cd "$(dirname "$AOS_BIN")" && pwd)"
  AOS_NAME="$(basename "$AOS_BIN")"
  APP_ABS="$(cd "$(dirname "$APP_FILE")" && pwd)/$(basename "$APP_FILE")"
  REC_ABS="$(cd "$(dirname "$REC_FILE")" && pwd)/$(basename "$REC_FILE")"

  OFFLINE_OUT="$(docker run --rm --network none \
    -v "$AOS_DIR:/bin-under-test:ro" \
    -v "$APP_ABS:/sample/app.aol:ro" \
    -v "$REC_ABS:/sample/recording.txt:ro" \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    mcr.microsoft.com/dotnet/runtime-deps:10.0 \
    "/bin-under-test/$AOS_NAME" run --local /sample/app.aol \
      --offering pinned-1 \
      --input "hello world" \
      --recording /sample/recording.txt)"

  if ! grep -q "Execution.Completed" <<<"$OFFLINE_OUT"; then
    echo "verify-no-outbound: offline --network none run did not reach Execution.Completed" >&2
    echo "$OFFLINE_OUT" >&2
    exit 1
  fi
  echo "verify-no-outbound: --network none run reached Execution.Completed."
fi
