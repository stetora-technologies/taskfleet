#!/bin/bash
# Builds the server and runs the probes against it across eight starts: without alerts, with
# alerts and the webhook sink down, with the sink up (the --test-alert switch, then a sink that
# moves and one that redirects), with a one-minute quiet threshold, with a delivery left waiting, alerts off and on
# again, then a one-day retention.
# Exit code is the probe result. Needs curl, jq and python3. Set MAILPIT_HOST to a Mailpit on
# 1025/8025 for the email checks; without it they are skipped.
set -eu
cd "$(dirname "$0")/../.."
export KEY=${KEY:-smoke-test-key-0123456789abcdef}
PORT=${PORT:-5089}
SINK_PORT=${SINK_PORT:-5090}
export BASE="http://127.0.0.1:$PORT"
OUT=$(mktemp -d)
export SINK_FILE="$OUT/hooks.jsonl"
export SINK_STATUS="$OUT/sink.status"
SERVER=; SINK=; LOG=

dotnet build src/TaskFleet.Server -c Release -o "$OUT/server" > "$OUT/build.log" || { cat "$OUT/build.log"; exit 1; }

export INGEST_KEY=${INGEST_KEY:-ingest-key-for-agents-0123456789}
export DASHBOARD_KEY=${DASHBOARD_KEY:-dashboard-key-for-people-0123456789}
KEYS=(--TaskFleet:ApiKey="$KEY" --TaskFleet:IngestKey="$INGEST_KEY" --TaskFleet:DashboardKey="$DASHBOARD_KEY")
ALERTS=(--TaskFleet:WebhookUrl="http://127.0.0.1:$SINK_PORT/hook" --TaskFleet:AlertTickSeconds=1 --TaskFleet:PublicUrl=http://taskfleet.example)
if [ -n "${MAILPIT_HOST:-}" ]; then
  export MAILPIT_API="http://$MAILPIT_HOST:8025"
  ALERTS+=(--TaskFleet:Email:Host="$MAILPIT_HOST" --TaskFleet:Email:Port=1025 --TaskFleet:Email:StartTls=false
           --TaskFleet:Email:From=taskfleet@example.test --TaskFleet:Email:To=ops@example.test)
  for _ in $(seq 1 20); do curl -sf "$MAILPIT_API/api/v1/info" > /dev/null && break; sleep 0.5; done
  curl -s -X DELETE "$MAILPIT_API/api/v1/messages" > /dev/null
fi

trap 'kill $SERVER $SINK 2>/dev/null; wait 2>/dev/null; rm -rf "$OUT"' EXIT

start_server() {
  dotnet "$OUT/server/TaskFleet.Server.dll" "${KEYS[@]}" --TaskFleet:DatabasePath="$OUT/taskfleet.db" --Urls="$BASE" "$@" > "$LOG" 2>&1 &
  SERVER=$!
  for _ in $(seq 1 40); do grep -q "Now listening" "$LOG" && break; sleep 0.5; done
  grep -q "Now listening" "$LOG" || { echo "server did not start:"; cat "$LOG"; exit 1; }
}
stop_server() { kill $SERVER; wait $SERVER 2>/dev/null || true; SERVER=; }
start_sink() {
  python3 tests/smoke/sink.py "$SINK_PORT" "$SINK_FILE" "$SINK_STATUS" & SINK=$!
  for _ in $(seq 1 20); do curl -s -o /dev/null "http://127.0.0.1:$SINK_PORT/" && break; sleep 0.5; done
}
stop_sink() { kill $SINK; wait $SINK 2>/dev/null || true; SINK=; }

# A server with a key for agents but none for people must refuse to start and say why.
if dotnet "$OUT/server/TaskFleet.Server.dll" --TaskFleet:IngestKey="$INGEST_KEY" --Urls="$BASE" \
     --TaskFleet:DatabasePath="$OUT/refuse.db" > "$OUT/refuse.log" 2>&1; then
  echo "FAIL server started with only an ingest key"; exit 1
fi
grep -q "DashboardKey" "$OUT/refuse.log" && echo "PASS refuses to start without a dashboard key" \
  || { echo "FAIL refusal message does not name DashboardKey:"; tail -5 "$OUT/refuse.log"; exit 1; }

# A webhook address without a scheme is refused the same way, and the test switch reports a relay
# with no sender in one line and exit 1 instead of a stack trace.
if dotnet "$OUT/server/TaskFleet.Server.dll" "${KEYS[@]}" --TaskFleet:WebhookUrl=hooks.example/x --Urls="$BASE" \
     --TaskFleet:DatabasePath="$OUT/refuse.db" > "$OUT/refuse2.log" 2>&1; then
  echo "FAIL server started with a webhook address without a scheme"; exit 1
fi
grep -q "WebhookUrl" "$OUT/refuse2.log" && echo "PASS refuses a webhook address without a scheme" \
  || { echo "FAIL refusal message does not name WebhookUrl:"; tail -5 "$OUT/refuse2.log"; exit 1; }
rc=0
dotnet "$OUT/server/TaskFleet.Server.dll" --test-alert "${KEYS[@]}" --TaskFleet:Email:Host=smtp.example.test --Urls="$BASE" \
     --TaskFleet:DatabasePath="$OUT/refuse.db" > "$OUT/refuse3.log" 2>&1 || rc=$?
if [ "$rc" = 1 ] && [ "$(wc -l < "$OUT/refuse3.log" | tr -d ' ')" = 1 ] && grep -q "Email:From" "$OUT/refuse3.log"; then
  echo "PASS --test-alert refuses in one line: $(cat "$OUT/refuse3.log")"
else
  echo "FAIL --test-alert with no From: exit $rc, output:"; cat "$OUT/refuse3.log"; exit 1
fi

# --check-settings is the installer's dry run: the first problem in one line and exit 1, or nothing and
# exit 0. A value the settings cannot hold, and a file with null where the model has "", are reported
# the same way, not as a stack trace.
rc=0
dotnet "$OUT/server/TaskFleet.Server.dll" --check-settings "${KEYS[@]}" --TaskFleet:Email:Host=smtp.example.test \
     --TaskFleet:Email:Port=bad-port --Urls="$BASE" > "$OUT/check1.log" 2>&1 || rc=$?
if [ "$rc" = 1 ] && [ "$(wc -l < "$OUT/check1.log" | tr -d ' ')" = 1 ] && grep -q "Email:Port" "$OUT/check1.log"; then
  echo "PASS --check-settings names a port that is not a number: $(cat "$OUT/check1.log")"
else
  echo "FAIL --check-settings with a bad port: exit $rc, output:"; cat "$OUT/check1.log"; exit 1
fi
printf '{ "TaskFleet": { "ApiKey": "%s", "Email": { "Host": "smtp.example.test", "From": null, "To": "ops@example.test" } } }\n' "$KEY" > "$OUT/check2.json"
rc=0
dotnet "$OUT/server/TaskFleet.Server.dll" --check-settings "$OUT/check2.json" > "$OUT/check2.log" 2>&1 || rc=$?
if [ "$rc" = 1 ] && [ "$(wc -l < "$OUT/check2.log" | tr -d ' ')" = 1 ] && grep -q "Email:From" "$OUT/check2.log"; then
  echo "PASS --check-settings reads a file and takes null as empty: $(cat "$OUT/check2.log")"
else
  echo "FAIL --check-settings with a null From: exit $rc, output:"; cat "$OUT/check2.log"; exit 1
fi
printf '{ "TaskFleet": { "ApiKey": "%s", "WebhookUrl": "http://127.0.0.1:%s/hook" } }\n' "$KEY" "$SINK_PORT" > "$OUT/check3.json"
if dotnet "$OUT/server/TaskFleet.Server.dll" --check-settings "$OUT/check3.json" > "$OUT/check3.log" 2>&1 && [ ! -s "$OUT/check3.log" ]; then
  echo "PASS --check-settings is silent on settings the server takes"
else
  echo "FAIL --check-settings on good settings (exit $?):"; cat "$OUT/check3.log"; exit 1
fi

# 1. No alerts configured: the probes. Incidents are recorded, nobody is told.
LOG="$OUT/server1.log"; start_server
tests/smoke/smoke.sh
stop_server

# 2. Alerts on, sink down. The two tasks already failing (NightlyExport's exit code 1, Report's
# missed start from the overdue probes) are noted, not announced.
LOG="$OUT/server2.log"; start_server "${ALERTS[@]}" --TaskFleet:QuietAfterMinutes=60
for _ in $(seq 1 20); do grep -q "already failing" "$LOG" && break; sleep 0.5; done
grep -q "2 already failing" "$LOG" && echo "PASS first start with alerts notes the failing tasks quietly" \
  || { echo "FAIL seeding line missing:"; grep -i alert "$LOG" || true; exit 1; }
tests/smoke/alerts.sh ingest
# The first webhook attempt must be on record before the restart: that is what proves the retry survives it.
for _ in $(seq 1 40); do grep -q "not delivered, attempt 1" "$LOG" && break; sleep 0.5; done
grep -q "not delivered, attempt 1" "$LOG" && echo "PASS first webhook attempt recorded before the restart" \
  || { echo "FAIL no failed attempt in the log:"; grep -i alert "$LOG" || true; exit 1; }
stop_server

# 3. Sink up, server back: the queue drains in order, nothing twice.
start_sink
LOG="$OUT/server3.log"; start_server "${ALERTS[@]}" --TaskFleet:QuietAfterMinutes=60
tests/smoke/alerts.sh restarted

# 4. The test switch sends one sample through every channel and opens no database.
if dotnet "$OUT/server/TaskFleet.Server.dll" --test-alert "${KEYS[@]}" "${ALERTS[@]}" --Urls="$BASE" \
     --TaskFleet:DatabasePath="$OUT/untouched.db" > "$OUT/test-alert.log" 2>&1 && [ ! -e "$OUT/untouched.db" ]; then
  echo "PASS --test-alert: $(paste -sd' ' "$OUT/test-alert.log")"
else
  echo "FAIL --test-alert (exit $?):"; cat "$OUT/test-alert.log"; ls "$OUT"; exit 1
fi
tests/smoke/alerts.sh tested
# A 307 or 308 keeps the POST, so one hop is followed. The others would turn it into a GET: a wrong
# address, not a receiver that is down, reported with the new address and not followed. Once the
# sink answers again, the retry goes through on schedule.
echo 308 > "$SINK_STATUS"
tests/smoke/alerts.sh moved
echo 302 > "$SINK_STATUS"
tests/smoke/alerts.sh redirected
for _ in $(seq 1 20); do grep -q "302 from the webhook" "$LOG" && break; sleep 0.5; done
grep -q "302 from the webhook, redirected to http://127.0.0.1:$SINK_PORT" "$LOG" && ! grep -q "/moved" "$LOG" && echo "PASS redirect reported by host only, not followed" \
  || { echo "FAIL no redirect line in the log:"; grep -i webhook "$LOG" || true; exit 1; }
: > "$SINK_STATUS"
tests/smoke/alerts.sh retried
stop_server

# 5. One-minute threshold: the first server goes quiet, then reports again.
LOG="$OUT/server4.log"; start_server "${ALERTS[@]}" --TaskFleet:QuietAfterMinutes=1
tests/smoke/alerts.sh quiet
stop_server

# A delivery still waiting when its channel is removed is dropped at the next start, not kept
# for the day the channel comes back. An outage is "not delivered", never "given up".
stop_sink
LOG="$OUT/server5a.log"; start_server "${ALERTS[@]}" --TaskFleet:QuietAfterMinutes=60
tests/smoke/alerts.sh stranded
for _ in $(seq 1 40); do grep -q "not delivered, attempt 1" "$LOG" && break; sleep 0.5; done
grep -q "not delivered, attempt 1" "$LOG" && ! grep -q "given up" "$LOG" && echo "PASS a delivery is left waiting" \
  || { echo "FAIL nothing waiting, or given up:"; grep -i alert "$LOG" || true; exit 1; }
stop_server

# 6. Alerts off, then on again: what happened while they were off is not announced, and the
# delivery left waiting is dropped.
LOG="$OUT/server5.log"; start_server --TaskFleet:AlertTickSeconds=1
for _ in $(seq 1 20); do grep -q "Dropped 1 unsent" "$LOG" && break; sleep 0.5; done
grep -q "Dropped 1 unsent" "$LOG" && echo "PASS the waiting delivery is dropped" \
  || { echo "FAIL no drop line:"; grep -i alert "$LOG" || true; exit 1; }
tests/smoke/alerts.sh off
stop_server
start_sink
LOG="$OUT/server6.log"; start_server "${ALERTS[@]}" --TaskFleet:QuietAfterMinutes=60 --TaskFleet:OverdueAfterMinutes=0
tests/smoke/alerts.sh rearmed
# With the grace at 0 the check is off: the task smoke.sh left overdue reads ok on this start.
h=$(curl -s -H "X-Api-Key: $KEY" "$BASE/api/tasks" | jq -r '.[] | select(.server=="WIN-SMOKE13" and .name=="Nightly") | .health')
[ "$h" = ok ] && echo "PASS OverdueAfterMinutes=0 turns the check off" || { echo "FAIL overdue shown with the check off: $h"; exit 1; }
stop_server

# 7. Retention of one day: old runs go, except the one an open incident still points at.
LOG="$OUT/server7.log"; start_server "${ALERTS[@]}" --TaskFleet:QuietAfterMinutes=60 --TaskFleet:RetentionDays=1
tests/smoke/alerts.sh pruned
# Back on with the default grace, and the start row that cleared Backup survived the prune.
h=$(curl -s -H "X-Api-Key: $KEY" "$BASE/api/tasks" | jq -r '.[] | select(.server=="WIN-SMOKE13") | .name + "=" + .health' | sort | paste -sd' ' -)
[ "$h" = "Backup=ok Legacy=never_run Nightly=overdue Report=failing" ] && echo "PASS retention keeps the start a due time rests on" \
  || { echo "FAIL after the prune: $h"; exit 1; }
stop_server
