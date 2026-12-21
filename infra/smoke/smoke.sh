#!/bin/sh
# Waits for readiness, starts SummarizeOnce and waits for Execution.Completed. Exits 0 only then.
set -eu
base=http://127.0.0.1:8080
headers='-H X-AgentOS-Tenant:local -H X-AgentOS-Principal:aos-api'
for i in $(seq 1 60); do
  if [ "$(curl -s -o /dev/null -w '%{http_code}' $base/health/ready)" = 200 ]; then break; fi
  sleep 1
done
curl -sf $base/health/live >/dev/null
curl -sf $base/health/ready >/dev/null
echo "smoke: ready"
curl -sf -X POST -H 'Content-Type: application/json' $headers \
  -d '{"idempotencyKey":"start:smoke0001","executionId":"smoke0001","applicationName":"SummarizeOnce","correlationId":"smoke","input":"hello world"}' \
  $base/v1/executions >/dev/null
echo "smoke: started"
for i in $(seq 1 60); do
  events=$(curl -sf $headers $base/v1/executions/smoke0001/events)
  case "$events" in
    *Execution.Completed*) echo "smoke: completed"; exit 0 ;;
    *Execution.Failed*) echo "smoke: failed: $events"; exit 1 ;;
  esac
  sleep 1
done
echo "smoke: did not finish in 60 seconds"; exit 1
