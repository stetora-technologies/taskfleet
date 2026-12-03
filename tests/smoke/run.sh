#!/bin/bash
# Builds the server, starts it on a spare port with a throwaway key and an empty database, runs
# smoke.sh against it, stops it. Exit code is the probe result. Needs curl and jq.
set -eu
cd "$(dirname "$0")/../.."
export KEY=${KEY:-smoke-test-key-0123456789abcdef}
PORT=${PORT:-5089}
export BASE="http://127.0.0.1:$PORT"
OUT=$(mktemp -d)

dotnet build src/TaskFleet.Server -c Release -o "$OUT/server" > "$OUT/build.log" || { cat "$OUT/build.log"; exit 1; }

export INGEST_KEY=${INGEST_KEY:-ingest-key-for-agents-0123456789}
export DASHBOARD_KEY=${DASHBOARD_KEY:-dashboard-key-for-people-0123456789}

# A server with a key for agents but none for people must refuse to start and say why.
if dotnet "$OUT/server/TaskFleet.Server.dll" --TaskFleet:IngestKey="$INGEST_KEY" --Urls="$BASE" \
     --TaskFleet:DatabasePath="$OUT/refuse.db" > "$OUT/refuse.log" 2>&1; then
  echo "FAIL server started with only an ingest key"; exit 1
fi
grep -q "DashboardKey" "$OUT/refuse.log" && echo "PASS refuses to start without a dashboard key" \
  || { echo "FAIL refusal message does not name DashboardKey:"; tail -5 "$OUT/refuse.log"; exit 1; }

dotnet "$OUT/server/TaskFleet.Server.dll" \
  --TaskFleet:ApiKey="$KEY" --TaskFleet:IngestKey="$INGEST_KEY" --TaskFleet:DashboardKey="$DASHBOARD_KEY" \
  --TaskFleet:DatabasePath="$OUT/taskfleet.db" --Urls="$BASE" \
  > "$OUT/server.log" 2>&1 &
SERVER=$!
trap 'kill $SERVER 2>/dev/null; wait $SERVER 2>/dev/null; rm -rf "$OUT"' EXIT

for _ in $(seq 1 40); do grep -q "Now listening" "$OUT/server.log" && break; sleep 0.5; done
grep -q "Now listening" "$OUT/server.log" || { echo "server did not start:"; cat "$OUT/server.log"; exit 1; }

tests/smoke/smoke.sh
