#!/usr/bin/env bash
# Start the service, register two subscribers pointed at its own verifying
# sink, push an event, and show the dashboard rows that result.
#
#   ./scripts/demo.sh
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PORT="${PORT:-5080}"
DB="$(mktemp -d)/demo.db"

cd "$ROOT"
dotnet run --project src/WebhookConsole.Api -c Release \
  --urls "http://localhost:${PORT}" --Db "$DB" &
API_PID=$!
trap 'kill $API_PID 2>/dev/null || true' EXIT

printf 'waiting for the service'
for _ in $(seq 1 60); do
  if curl -sf "http://localhost:${PORT}/healthz" >/dev/null 2>&1; then break; fi
  printf '.'; sleep 1
done
echo

# Two subscribers on the same topic. The second points at a port nothing is
# listening on, so the retry ladder and the dead-letter path are exercised
# rather than just described.
curl -s -X POST "http://localhost:${PORT}/api/subscriptions" \
  -H 'content-type: application/json' \
  -d "{\"id\":\"sub-good\",\"topic\":\"demand.updated\",\"url\":\"http://localhost:${PORT}/sink/whsec_demo\",\"secret\":\"whsec_demo\"}" >/dev/null

curl -s -X POST "http://localhost:${PORT}/api/subscriptions" \
  -H 'content-type: application/json' \
  -d '{"id":"sub-dead","topic":"demand.updated","url":"http://localhost:9/nothing","secret":"whsec_demo"}' >/dev/null

echo "subscribers:"
curl -s "http://localhost:${PORT}/api/subscriptions" | python3 -m json.tool

echo
echo "publishing five events..."
for i in $(seq 1 5); do
  curl -s -X POST "http://localhost:${PORT}/api/events" \
    -H 'content-type: application/json' \
    -d "{\"topic\":\"demand.updated\",\"data\":{\"seq\":$i}}" >/dev/null
done

echo "waiting for the retry ladder on the dead endpoint to finish..."
sleep 12

echo
echo "per-subscriber health:"
curl -s "http://localhost:${PORT}/api/health/subscribers" | python3 -m json.tool

echo
echo "dashboard: http://localhost:${PORT}/"
echo "press ctrl-c to stop"
wait $API_PID
