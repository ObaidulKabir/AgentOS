#!/bin/sh
# The Market Brief demo: checks the HTTPS rules, gets a token from the development identity
# provider, starts Market Brief and reads its event stream until the execution ends.
# Exits 0 only when the execution completed.
set -eu
api=https://api:8443
tls="--cacert /certs/ca.crt"
fail() { echo "demo: FAILED: $*"; exit 1; }

for i in $(seq 1 90); do
  [ "$(curl -s $tls -o /dev/null -w '%{http_code}' $api/health/ready)" = 200 ] && break
  sleep 1
done
[ "$(curl -s $tls -o /dev/null -w '%{http_code}' $api/health/ready)" = 200 ] || fail "the server is not ready on $api"
echo "demo: the server is ready on HTTPS"

token=$(curl -sf $tls -d grant_type=client_credentials -d client_id=demo-runner -d client_secret=demo -d scope=agentos \
  https://idp:8443/agentos/token | sed -n 's/.*"access_token" *: *"\([^"]*\)".*/\1/p')
[ -n "$token" ] || fail "no token from the identity provider"
echo "demo: got a token from the development identity provider"

code=$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $token" http://api:8080/v1/executions/none)
[ "$code" = 400 ] || fail "a token over plain HTTP from another machine got $code, not 400"
echo "demo: a token sent over plain HTTP from another container is refused (400)"

code=$(curl -s $tls -o /dev/null -w '%{http_code}' $api/v1/executions/none)
[ "$code" = 401 ] || fail "a request without a token got $code, not 401"
echo "demo: a request without a token is refused (401)"

id="brief-$(date +%s)"
code=$(curl -s $tls -o /tmp/start.json -w '%{http_code}' -X POST -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
  -d "{\"idempotencyKey\":\"start:$id\",\"executionId\":\"$id\",\"applicationName\":\"MarketBrief\",\"correlationId\":\"demo\",\"input\":\"EU payments\"}" \
  $api/v1/executions)
[ "$code" = 201 ] || fail "starting Market Brief got $code: $(cat /tmp/start.json)"
echo "demo: started Market Brief as execution $id"

curl -sN $tls --max-time 120 -H "Authorization: Bearer $token" "$api/v1/executions/$id/events/stream" > /tmp/events.txt || true
types=$(sed -n 's/^event: *//p' /tmp/events.txt | tr '\n' ' ')
[ -n "$types" ] || types=$(grep -o '"type":"[^"]*"' /tmp/events.txt | cut -d'"' -f4 | tr '\n' ' ')
echo "demo: events: $types"
case "$types" in
  *Execution.Completed*) echo "demo: Market Brief completed"; exit 0 ;;
  *) fail "the execution did not complete" ;;
esac
