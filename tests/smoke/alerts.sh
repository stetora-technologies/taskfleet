#!/bin/bash
# Alert probes, in phases that run.sh calls between server restarts. Needs BASE, KEY and
# SINK_FILE (the webhook sink's output, one JSON per line). MAILPIT_API turns the email checks on.
# Run times are in 2030: anything older than the server's enrolment is imported quietly, and these
# must be announced.
set -u
BASE=${BASE:-http://127.0.0.1:5080}
KEY=${KEY:?set KEY to the API key of the server}
SINK_FILE=${SINK_FILE:?set SINK_FILE to the sink output file}
MAILPIT_API=${MAILPIT_API:-}
J='Content-Type: application/json'
pass=0; fail=0

chk() { if [ "$2" = "$3" ]; then echo "PASS $1: $2"; pass=$((pass+1)); else echo "FAIL $1: got [$2] want [$3]"; fail=$((fail+1)); fi; }
get()  { curl -s -H "X-Api-Key: $KEY" "$BASE/api/$1"; }
post() { curl -s -o /dev/null -w '%{http_code}' -X POST -H "X-Api-Key: $KEY" -H "$J" -d "$2" "$BASE/api/$1"; }
# Polls a command until its output is the wanted value or the seconds run out; prints the last output.
wait_for() { local want=$1 secs=$2 got=; shift 2; for _ in $(seq 1 $((secs*2))); do got=$("$@"); [ "$got" = "$want" ] && break; sleep 0.5; done; echo "$got"; }
hooks()  { if [ -f "$SINK_FILE" ]; then wc -l < "$SINK_FILE" | tr -d ' '; else echo 0; fi; }
kinds()  { if [ -f "$SINK_FILE" ]; then jq -r '.kind' "$SINK_FILE" | paste -sd' ' -; else echo ""; fi; }
mails()  { curl -s "$MAILPIT_API/api/v1/messages" | jq -r '.messages | length'; }
subjects() { curl -s "$MAILPIT_API/api/v1/messages" | jq -r '[.messages[].Subject] | reverse | join(" | ")'; }

# Bodies are built in variables before they reach chk: the old bash on macOS mangles escaped
# quotes inside nested substitutions, and did so quietly enough to turn a 400 into a pass.
task() { printf '{"path":"\\\\Ops\\\\%s","name":"%s","enabled":true,"state":"Ready","runAs":null,"author":null,"actions":null,"triggers":"","lastRunUtc":%s,"lastResult":%s,"nextRunUtc":null,"missedRuns":0,"definitionXml":null}' "$1" "$1" "${2:-null}" "${3:-null}"; }
inv() { printf '{"server":"%s","agentVersion":"0.2.0","sentUtc":"%s","historyLogEnabled":%s,"tasks":[%s]}' "$1" "$2" "$3" "$4"; }
ev() { printf '{"recordId":%s,"eventId":%s,"timeUtc":"%s","taskPath":"\\\\Ops\\\\%s","instanceId":"%s","resultCode":%s,"actionName":null,"userContext":null}' "$1" "$2" "$3" "$4" "$5" "$6"; }

case ${1:-} in
ingest)
  # Alerts on, sink down. Flaky fails, recovers and fails again in one batch, with Gone failing in
  # between; the alerts must come out in that order. Gone is then dropped from a complete scan,
  # which must end its incident without a recovery message.
  FLAKY=$(task Flaky); GONE=$(task Gone)
  INV5=$(inv WIN-SMOKE05 2030-01-01T09:00:00Z true "$FLAKY,$GONE")
  chk "a1 inventory" "$(post ingest/inventory "$INV5")" 200
  E1=$(ev 1 100 2030-01-01T03:00:00Z Flaky a1 null); E2=$(ev 2 201 2030-01-01T03:00:10Z Flaky a1 1); E3=$(ev 3 102 2030-01-01T03:00:10Z Flaky a1 null)
  E4=$(ev 4 100 2030-01-01T04:00:00Z Flaky a2 null); E5=$(ev 5 201 2030-01-01T04:00:10Z Flaky a2 0); E6=$(ev 6 102 2030-01-01T04:00:10Z Flaky a2 null)
  E7=$(ev 7 100 2030-01-01T05:00:00Z Gone g1 null); E8=$(ev 8 201 2030-01-01T05:00:10Z Gone g1 2); E9=$(ev 9 102 2030-01-01T05:00:10Z Gone g1 null)
  E10=$(ev 10 100 2030-01-01T06:00:00Z Flaky a3 null); E11=$(ev 11 201 2030-01-01T06:00:10Z Flaky a3 1); E12=$(ev 12 102 2030-01-01T06:00:10Z Flaky a3 null)
  EVT5="{\"server\":\"WIN-SMOKE05\",\"events\":[$E1,$E2,$E3,$E4,$E5,$E6,$E7,$E8,$E9,$E10,$E11,$E12]}"
  chk "a2 failure, recovery, another task's failure, failure again, one batch" "$(post ingest/events "$EVT5")" 200
  INV5B=$(inv WIN-SMOKE05 2030-01-01T09:05:00Z true "$FLAKY")
  chk "a5 complete scan without Gone" "$(post ingest/inventory "$INV5B")" 200
  if [ -n "$MAILPIT_API" ]; then
    chk "a3 four emails" "$(wait_for 4 20 mails)" 4
    chk "a3 subjects in the order recorded" "$(subjects)" '[TaskFleet] Failing: Flaky on WIN-SMOKE05 | [TaskFleet] Recovered: Flaky on WIN-SMOKE05 | [TaskFleet] Failing: Gone on WIN-SMOKE05 | [TaskFleet] Failing: Flaky on WIN-SMOKE05'
  fi
  sleep 3
  chk "a4 sink down, nothing delivered by webhook" "$(hooks)" 0
  ;;
restarted)
  # Sink up, server restarted: the queue drains in order after the retry wait, nothing twice.
  chk "b1 webhook deliveries arrive in the order recorded" "$(wait_for 'task_failing task_recovered task_failing task_failing' 60 kinds)" 'task_failing task_recovered task_failing task_failing'
  chk "b2 paths" "$(jq -r '.path' "$SINK_FILE" | paste -sd' ' -)" '\Ops\Flaky \Ops\Flaky \Ops\Gone \Ops\Flaky'
  chk "b3 text starts with the subject" "$(jq -r '.text | split("\n")[0]' "$SINK_FILE" | head -1)" '[TaskFleet] Failing: Flaky on WIN-SMOKE05'
  chk "b3 link uses the public url" "$(jq -r '.url' "$SINK_FILE" | head -1 | sed 's/[0-9]*$//')" 'http://taskfleet.example/#task='
  [ -n "$MAILPIT_API" ] && chk "b4 no email repeated" "$(mails)" 4
  # A server with history off: only the last result changes. 1 opens, a later 0 closes.
  H1=$(task NoHistory '"2030-01-01T09:00:00Z"' 1); H0=$(task NoHistory '"2030-01-01T10:00:00Z"' 0)
  INV6A=$(inv WIN-SMOKE06 2030-01-01T10:00:00Z false "$H1")
  INV6B=$(inv WIN-SMOKE06 2030-01-01T10:01:00Z false "$H1")
  INV6C=$(inv WIN-SMOKE06 2030-01-01T10:02:00Z false "$H0")
  chk "b5 history off, last result 1" "$(post ingest/inventory "$INV6A")" 200
  chk "b5 opens an incident from the last result" "$(wait_for 5 10 hooks)" 5
  chk "b5 note" "$(tail -1 "$SINK_FILE" | jq -r '.note')" 'Last run result 1'
  chk "b6 same result again changes nothing" "$(post ingest/inventory "$INV6B")" 200
  chk "b7 later run with result 0" "$(post ingest/inventory "$INV6C")" 200
  chk "b7 recovery" "$(wait_for 6 10 hooks)" 6
  chk "b7 kind" "$(tail -1 "$SINK_FILE" | jq -r '.kind')" task_recovered
  [ -n "$MAILPIT_API" ] && chk "b8 six emails" "$(wait_for 6 10 mails)" 6
  ;;
quiet)
  # Threshold one minute: the first server, last seen in the first start, goes quiet, then reports.
  # Silence counts from the server's own start too, so a restart never flags every agent at once.
  T0=$(date +%s)
  q() { if [ -f "$SINK_FILE" ]; then jq -r 'select(.server=="WIN-SMOKE01" and (.kind=="agent_quiet" or .kind=="agent_back")) | .kind' "$SINK_FILE" | paste -sd' ' -; else echo ""; fi; }
  chk "d1 agent quiet after a minute" "$(wait_for agent_quiet 100 q)" agent_quiet
  chk "d1 only once the server itself has been up a minute" "$(( $(date +%s) - T0 >= 58 ))" 1
  chk "d1 servers api says quiet" "$(get servers | jq -r '.[] | select(.name=="WIN-SMOKE01") | .quiet')" true
  chk "d1 subject" "$(jq -r 'select(.server=="WIN-SMOKE01" and .kind=="agent_quiet") | .text | split("\n")[0]' "$SINK_FILE")" '[TaskFleet] Agent quiet: WIN-SMOKE01'
  INV1='{"server":"WIN-SMOKE01","agentVersion":"0.2.0","sentUtc":"2030-01-01T11:00:00Z","historyLogEnabled":true,"tasks":[],"partial":true}'
  chk "d2 the agent reports again" "$(post ingest/inventory "$INV1")" 200
  chk "d2 agent back" "$(wait_for 'agent_quiet agent_back' 10 q)" 'agent_quiet agent_back'
  chk "d2 servers api no longer quiet" "$(get servers | jq -r '.[] | select(.name=="WIN-SMOKE01") | .quiet')" false
  ;;
off)
  # No channel configured: a failure is recorded and discarded, not kept for later.
  STALE=$(task Stale)
  INV7=$(inv WIN-SMOKE07 2030-01-01T12:00:00Z true "$STALE")
  chk "e0 inventory with alerts off" "$(post ingest/inventory "$INV7")" 200
  S1=$(ev 1 100 2030-01-01T12:00:00Z Stale s1 null); S2=$(ev 2 201 2030-01-01T12:00:10Z Stale s1 1); S3=$(ev 3 102 2030-01-01T12:00:10Z Stale s1 null)
  EVT7="{\"server\":\"WIN-SMOKE07\",\"events\":[$S1,$S2,$S3]}"
  chk "e0 failure with alerts off" "$(post ingest/events "$EVT7")" 200
  sleep 3
  hooks > "$SINK_FILE.before"
  ;;
rearmed)
  # Alerts back on: nothing from the off period goes out, a new failure does. The count is from
  # before this server started, since its first tick runs before any probe can look.
  N=$(cat "$SINK_FILE.before"); sleep 4
  chk "e1 nothing announced from the off period" "$(hooks)" "$N"
  F1=$(ev 4 100 2030-01-01T13:00:00Z Fresh f1 null); F2=$(ev 5 201 2030-01-01T13:00:10Z Fresh f1 3); F3=$(ev 6 102 2030-01-01T13:00:10Z Fresh f1 null)
  EVT7B="{\"server\":\"WIN-SMOKE07\",\"events\":[$F1,$F2,$F3]}"
  chk "e2 a new failure" "$(post ingest/events "$EVT7B")" 200
  chk "e2 is announced" "$(wait_for $((N+1)) 10 hooks)" $((N+1))
  chk "e2 path" "$(tail -1 "$SINK_FILE" | jq -r '.path')" '\Ops\Fresh'
  ;;
tested)
  # --test-alert sent one sample failure through the webhook.
  chk "c1 test alert reached the sink" "$(hooks)" 7
  chk "c1 kind" "$(tail -1 "$SINK_FILE" | jq -r '.kind')" task_failing
  [ -n "$MAILPIT_API" ] && chk "c2 test alert emailed" "$(mails)" 7
  ;;
*) echo "usage: alerts.sh ingest|restarted|tested|quiet|off|rearmed"; exit 2 ;;
esac

echo "SUMMARY ($1): pass=$pass fail=$fail"
[ "$fail" -eq 0 ]
