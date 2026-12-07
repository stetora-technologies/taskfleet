#!/bin/bash
# End-to-end probes against a running server. run.sh starts one for you; or point BASE and KEY
# at your own. Every check prints PASS or FAIL and the script exits 1 if anything failed.
set -u
BASE=${BASE:-http://127.0.0.1:5080}
KEY=${KEY:?set KEY to the API key of the server}
J='Content-Type: application/json'
pass=0; fail=0

chk() { if [ "$2" = "$3" ]; then echo "PASS $1: $2"; pass=$((pass+1)); else echo "FAIL $1: got [$2] want [$3]"; fail=$((fail+1)); fi; }
code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
get()  { curl -s -H "X-Api-Key: $KEY" "$BASE/api/$1"; }
post() { curl -s -w '\n%{http_code}' -X POST -H "X-Api-Key: $KEY" -H "$J" -d "$2" "$BASE/api/$1"; }

# --- dashboard and auth ---
chk "dashboard served"        "$(code $BASE/)" 200
chk "dashboard names itself"  "$(curl -s $BASE/ | grep -c TaskFleet | awk '{print ($1>=1)?"yes":"no"}')" yes
chk "no key"                  "$(code $BASE/api/servers)" 401
chk "wrong key"               "$(code -H 'X-Api-Key: wrong' $BASE/api/servers)" 401
chk "right key"               "$(code -H "X-Api-Key: $KEY" $BASE/api/servers)" 200
chk "empty fleet"             "$(get servers)" '[]'

# --- one server, one task, one failing run ---
INV='{"server":"WIN-SMOKE01","agentVersion":"0.1.0","sentUtc":"2026-12-02T09:00:00Z","historyLogEnabled":true,"tasks":[{"path":"\\Ops\\NightlyExport","name":"NightlyExport","enabled":true,"state":"Ready","runAs":"CONTOSO\\svc-export","author":"CONTOSO\\admin","actions":"C:\\Jobs\\export.exe /full","triggers":"Daily at 03:00","lastRunUtc":"2026-12-02T03:00:30Z","lastResult":0,"nextRunUtc":"2026-12-03T03:00:00Z","missedRuns":0,"definitionXml":"<Task/>"}]}'
chk "inventory accepted"      "$(post ingest/inventory "$INV" | tail -1)" 200

I=7f3c2a10-aaaa-bbbb-cccc-000000000001; P='\\Ops\\NightlyExport'
EVT="{\"server\":\"WIN-SMOKE01\",\"events\":[
{\"recordId\":1001,\"eventId\":100,\"timeUtc\":\"2026-12-02T03:00:00Z\",\"taskPath\":\"$P\",\"instanceId\":\"$I\",\"resultCode\":null,\"actionName\":null,\"userContext\":\"CONTOSO\\\\svc-export\"},
{\"recordId\":1002,\"eventId\":200,\"timeUtc\":\"2026-12-02T03:00:01Z\",\"taskPath\":\"$P\",\"instanceId\":\"$I\",\"resultCode\":null,\"actionName\":\"C:\\\\Jobs\\\\export.exe\",\"userContext\":null},
{\"recordId\":1003,\"eventId\":201,\"timeUtc\":\"2026-12-02T03:00:30Z\",\"taskPath\":\"$P\",\"instanceId\":\"$I\",\"resultCode\":1,\"actionName\":\"C:\\\\Jobs\\\\export.exe\",\"userContext\":null},
{\"recordId\":1004,\"eventId\":102,\"timeUtc\":\"2026-12-02T03:00:30Z\",\"taskPath\":\"$P\",\"instanceId\":\"$I\",\"resultCode\":null,\"actionName\":null,\"userContext\":null}]}"
chk "events accepted"         "$(post ingest/events "$EVT" | head -1)" '{"accepted":4}'
chk "events re-sent, ignored" "$(post ingest/events "$EVT" | head -1)" '{"accepted":0}'

T=$(get tasks)
chk "one task"                "$(echo "$T" | jq 'length')" 1
chk "health failing"          "$(echo "$T" | jq -r '.[0].health')" failing
chk "last run failed"         "$(echo "$T" | jq -r '.[0].lastRunStatus')" failed
chk "scheduler said 0"        "$(echo "$T" | jq -r '.[0].lastResultText')" 0
chk "note names the code"     "$(echo "$T" | jq -r '.[0].lastRunNote')" 'Action exited with code 1'

ID=$(echo "$T" | jq '.[0].id'); D=$(get tasks/$ID)
chk "one run"                 "$(echo "$D" | jq '.runs|length')" 1
chk "run failed"              "$(echo "$D" | jq -r '.runs[0].status')" failed
chk "run exit code"           "$(echo "$D" | jq '.runs[0].exitCode')" 1
chk "run started"             "$(echo "$D" | jq -r '.runs[0].startedUtc' | cut -c1-19)" 2026-12-02T03:00:00
chk "run finished"            "$(echo "$D" | jq -r '.runs[0].finishedUtc' | cut -c1-19)" 2026-12-02T03:00:30
chk "author"                  "$(echo "$D" | jq -r '.author')" 'CONTOSO\admin'
chk "unknown task is 404"     "$(code -H "X-Api-Key: $KEY" $BASE/api/tasks/999)" 404

SV=$(get servers)
chk "server listed"           "$(echo "$SV" | jq -r '.[0].name')" WIN-SMOKE01
chk "server task count"       "$(echo "$SV" | jq '.[0].taskCount')" 1
chk "server history flag"     "$(echo "$SV" | jq '.[0].historyEnabled')" true
chk "server not quiet"        "$(echo "$SV" | jq '.[0].quiet')" false
chk "dashboard opens a task from the url" "$(curl -s $BASE/ | grep -c '#task=' | awk '{print ($1>=1)?"yes":"no"}')" yes

# --- unreadable definition vs no trigger ---
INV2='{"server":"WIN-SMOKE02","agentVersion":"0.1.0","sentUtc":"2026-12-02T22:00:00Z","historyLogEnabled":true,"tasks":[{"path":"\\Ops\\LockedDown","name":"LockedDown","enabled":true,"state":"Ready","runAs":null,"author":null,"actions":null,"triggers":null,"lastRunUtc":null,"lastResult":null,"nextRunUtc":null,"missedRuns":0,"definitionXml":null},{"path":"\\Ops\\ManualOnly","name":"ManualOnly","enabled":true,"state":"Ready","runAs":"SYSTEM","author":"ops","actions":"C:\\Jobs\\manual.exe","triggers":"","lastRunUtc":null,"lastResult":null,"nextRunUtc":null,"missedRuns":0,"definitionXml":"<Task/>"}]}'
chk "second server accepted"  "$(post ingest/inventory "$INV2" | tail -1)" 200
T2=$(get tasks | jq -c '[.[] | select(.server=="WIN-SMOKE02")]')
chk "null schedule kept null" "$(echo "$T2" | jq -r '.[] | select(.name=="LockedDown") | .triggers')" null
chk "empty schedule kept"     "$(echo "$T2" | jq -r '.[] | select(.name=="ManualOnly") | .triggers | length')" 0

# --- partial inventories: only a complete scan may make tasks disappear ---
# Bodies are built in variables first: the old bash on macOS mangles nested substitutions.
task() { printf '{"path":"\\\\Ops\\\\%s","name":"%s","enabled":true,"state":"Ready","runAs":null,"author":null,"actions":null,"triggers":"","lastRunUtc":null,"lastResult":null,"nextRunUtc":null,"missedRuns":0,"definitionXml":null}' "$1" "$1"; }
names() { get tasks | jq -c "[.[] | select(.server==\"$1\") | .name] | sort"; }
A=$(task A); B=$(task B)
HEAD3='"server":"WIN-SMOKE03","agentVersion":"0.2.0","historyLogEnabled":true'
P0="{$HEAD3,\"sentUtc\":\"2026-12-03T09:00:00Z\",\"tasks\":[$A,$B],\"partial\":true}"
P1="{$HEAD3,\"sentUtc\":\"2026-12-03T09:05:00Z\",\"tasks\":[$A],\"partial\":true}"
P2="{$HEAD3,\"sentUtc\":\"2026-12-03T09:10:00Z\",\"tasks\":[$A]}"
P3="{$HEAD3,\"sentUtc\":\"2026-12-03T09:15:00Z\",\"tasks\":[],\"partial\":true}"
P4="{$HEAD3,\"sentUtc\":\"2026-12-03T09:20:00Z\",\"tasks\":null}"
P5='{"server":"WIN-SMOKE03","events":null}'

chk "p0 first ever report may be partial" "$(post ingest/inventory "$P0" | tail -1)" 200
chk "p0 both tasks present"              "$(names WIN-SMOKE03)" '["A","B"]'
chk "p1 partial report with A only"      "$(post ingest/inventory "$P1" | tail -1)" 200
chk "p1 B survives a partial scan"       "$(names WIN-SMOKE03)" '["A","B"]'
chk "p2 v0.1 report, no partial field"   "$(post ingest/inventory "$P2" | tail -1)" 200
chk "p2 B gone after a complete scan"    "$(names WIN-SMOKE03)" '["A"]'
chk "p3 empty partial changes nothing"   "$(post ingest/inventory "$P3" | tail -1)" 200
chk "p3 A still there"                   "$(names WIN-SMOKE03)" '["A"]'
chk "p4 null task list is 400"           "$(post ingest/inventory "$P4" | tail -1)" 400
chk "p5 null event list is 400"          "$(post ingest/events "$P5" | tail -1)" 400

# --- overdue: a scheduled start that passed with no start recorded, confirmed by a later report ---
# Times are synthetic; the server never looks at its own clock for this. Grace is the default hour.
# Collected and sent differ on purpose: the rule must read the collection time.
otask() { printf '{"path":"\\\\Ops\\\\%s","name":"%s","enabled":true,"state":"Ready","runAs":null,"author":null,"actions":null,"triggers":"Daily at 10:00","lastRunUtc":"%s","lastResult":0,"nextRunUtc":"%s","missedRuns":0,"definitionXml":null,"nextStartUtc":"%s","randomDelay":"%s","scheduleKey":"%s"}' "$1" "$1" "$2" "$3" "$3" "${5:-00:00:00}" "$4"; }
orep() { printf '{"server":"%s","agentVersion":"0.4.0","sentUtc":"%s","collectedUtc":"%s","historyLogEnabled":true,"tasks":[%s],"partial":%s}' "${OSRV:-WIN-SMOKE13}" "$2" "$1" "$3" "${4:-false}"; }
due_of() { get tasks | jq -r ".[] | select(.server==\"${OSRV:-WIN-SMOKE13}\" and .name==\"$1\") | .health + \" \" + ((.dueUtc // \"none\")[0:19])"; }
T1=$(otask Nightly 2029-12-31T10:00:05Z 2030-01-01T10:00:00Z k1); R1=$(orep 2030-01-01T09:00:00Z 2030-01-01T09:00:30Z "$T1")
chk "o1 first report accepted"                   "$(post ingest/inventory "$R1" | tail -1)" 200
chk "o1 due time taken, not overdue yet"         "$(due_of Nightly)" "ok 2030-01-01T10:00:00"
R1b=$(orep 2030-01-01T10:59:00Z 2030-01-01T11:01:00Z "$T1")
chk "o1b collected inside the grace, sent after" "$(post ingest/inventory "$R1b" | tail -1)" 200
chk "o1b the collection time counts"             "$(due_of Nightly)" "ok 2030-01-01T10:00:00"
T2=$(otask Nightly 2029-12-31T10:00:05Z 2030-01-02T10:00:00Z k1); R2=$(orep 2030-01-01T11:30:00Z 2030-01-01T11:30:30Z "$T2")
chk "o2 report after the grace, no start"        "$(post ingest/inventory "$R2" | tail -1)" 200
chk "o2 overdue, due time held"                  "$(due_of Nightly)" "overdue 2030-01-01T10:00:00"
T3=$(otask Nightly 2030-01-01T10:00:05Z 2030-01-02T10:00:00Z k1); R3=$(orep 2030-01-01T11:35:00Z 2030-01-01T11:35:30Z "$T3")
chk "o3 a start reported"                        "$(post ingest/inventory "$R3" | tail -1)" 200
chk "o3 ok, on to the next due time"             "$(due_of Nightly)" "ok 2030-01-02T10:00:00"
T4=$(otask Nightly 2030-01-01T10:00:05Z 2030-01-02T15:00:00Z k2); R4=$(orep 2030-01-02T10:05:00Z 2030-01-02T10:05:30Z "$T4")
chk "o4 schedule edited around the due time"     "$(post ingest/inventory "$R4" | tail -1)" 200
chk "o4 the new due time, not the old one held"  "$(due_of Nightly)" "ok 2030-01-02T15:00:00"
T5=$(otask Nightly 2030-01-01T10:00:05Z 2030-01-03T15:00:00Z k2); R5=$(orep 2030-01-02T14:59:55Z 2030-01-02T15:00:20Z "$T5")
chk "o5 walk began before the start, read after" "$(post ingest/inventory "$R5" | tail -1)" 200
chk "o5 due time held through the straddle"      "$(due_of Nightly)" "ok 2030-01-02T15:00:00"
R6=$(orep 2030-01-02T16:30:00Z 2030-01-02T16:30:30Z "$T5")
chk "o6 confirmed after the grace"               "$(post ingest/inventory "$R6" | tail -1)" 200
chk "o6 overdue"                                 "$(due_of Nightly)" "overdue 2030-01-02T15:00:00"
# An old agent's task, next run time and all: nothing but the vouched-for start may set a due time.
L='{"path":"\\Ops\\Legacy","name":"Legacy","enabled":true,"state":"Ready","runAs":null,"author":null,"actions":null,"triggers":"Daily at 10:00","lastRunUtc":null,"lastResult":null,"nextRunUtc":"2030-01-03T10:00:00Z","missedRuns":0,"definitionXml":null}'
RL="{\"server\":\"WIN-SMOKE13\",\"agentVersion\":\"0.3.0\",\"sentUtc\":\"2030-01-02T16:31:00Z\",\"historyLogEnabled\":true,\"tasks\":[$L],\"partial\":true}"
chk "o7 an old agent's report accepted"          "$(post ingest/inventory "$RL" | tail -1)" 200
chk "o7 it owes nothing"                         "$(due_of Legacy)" "never_run none"
chk "o7 the other task is left as it was"        "$(due_of Nightly)" "overdue 2030-01-02T15:00:00"
# A start row that satisfies a held due time must survive retention, or a quiet agent's task would
# turn overdue again the day its proof was pruned. Dated 2020 so that any retention period prunes
# around it; partial reports leave Nightly alone.
TB=$(otask Backup 2019-12-31T10:00:05Z 2020-01-01T10:00:00Z b1); RB1=$(orep 2020-01-01T09:00:00Z 2020-01-01T09:00:30Z "$TB" true)
chk "o8 a second task, due at 10:00"             "$(post ingest/inventory "$RB1" | tail -1)" 200
RB2=$(orep 2020-01-01T11:30:00Z 2020-01-01T11:30:30Z "$TB" true)
chk "o8 report after the grace, no start"        "$(post ingest/inventory "$RB2" | tail -1)" 200
chk "o8 overdue, due time held"                  "$(due_of Backup)" "overdue 2020-01-01T10:00:00"
PB='\\Ops\\Backup'; IB=7f3c2a10-aaaa-bbbb-cccc-000000000013
EVB="{\"server\":\"WIN-SMOKE13\",\"events\":[
{\"recordId\":1301,\"eventId\":100,\"timeUtc\":\"2020-01-01T10:00:10Z\",\"taskPath\":\"$PB\",\"instanceId\":\"$IB\",\"resultCode\":null,\"actionName\":null,\"userContext\":null},
{\"recordId\":1302,\"eventId\":102,\"timeUtc\":\"2020-01-01T10:00:40Z\",\"taskPath\":\"$PB\",\"instanceId\":\"$IB\",\"resultCode\":null,\"actionName\":null,\"userContext\":null}]}"
chk "o9 a late start arrives through the event log" "$(post ingest/events "$EVB" | head -1)" '{"accepted":2}'
chk "o9 cleared by the run row, no report needed"   "$(due_of Backup)" "ok 2020-01-01T10:00:00"
# A random delay stretches the grace. A skipped launch (322) and a missed start (153) are not starts:
# the due time stays held through both, on the read side and when the next report comes in.
TR=$(otask Report 2030-01-04T10:00:05Z 2030-01-05T10:00:00Z r1 04:00:00); RR1=$(orep 2030-01-05T09:00:00Z 2030-01-05T09:00:30Z "$TR" true)
chk "o10 a task with a four-hour random delay"      "$(post ingest/inventory "$RR1" | tail -1)" 200
RR2=$(orep 2030-01-05T11:30:00Z 2030-01-05T11:30:30Z "$TR" true)
chk "o10 inside grace plus delay"                   "$(post ingest/inventory "$RR2" | tail -1)" 200
chk "o10 not overdue yet"                           "$(due_of Report)" "ok 2030-01-05T10:00:00"
RR3=$(orep 2030-01-05T15:30:00Z 2030-01-05T15:30:30Z "$TR" true)
chk "o10 past grace plus delay"                     "$(post ingest/inventory "$RR3" | tail -1)" 200
chk "o10 overdue"                                   "$(due_of Report)" "overdue 2030-01-05T10:00:00"
PR='\\Ops\\Report'; IR=7f3c2a10-aaaa-bbbb-cccc-000000000014
EVR="{\"server\":\"WIN-SMOKE13\",\"events\":[{\"recordId\":1401,\"eventId\":322,\"timeUtc\":\"2030-01-05T10:00:00Z\",\"taskPath\":\"$PR\",\"instanceId\":\"$IR\",\"resultCode\":null,\"actionName\":null,\"userContext\":null}]}"
chk "o11 a launch refused at the due time"          "$(post ingest/events "$EVR" | head -1)" '{"accepted":1}'
chk "o11 a skipped launch is not a start"           "$(due_of Report)" "overdue 2030-01-05T10:00:00"
EVM="{\"server\":\"WIN-SMOKE13\",\"events\":[{\"recordId\":1402,\"eventId\":153,\"timeUtc\":\"2030-01-05T10:00:05Z\",\"taskPath\":\"$PR\",\"instanceId\":null,\"resultCode\":null,\"actionName\":null,\"userContext\":null}]}"
chk "o11 a missed start at the due time"            "$(post ingest/events "$EVM" | head -1)" '{"accepted":1}'
TR2=$(otask Report 2030-01-04T10:00:05Z 2030-01-06T10:00:00Z r1 04:00:00); RR4=$(orep 2030-01-05T16:00:00Z 2030-01-05T16:00:30Z "$TR2" true)
chk "o11 the next report after the miss"            "$(post ingest/inventory "$RR4" | tail -1)" 200
chk "o11 a missed start is not one either: held"    "$(due_of Report)" "failing 2030-01-05T10:00:00"
# A task gone from a complete scan owes nothing; back again, it starts fresh rather than overdue.
OSRV=WIN-SMOKE14
TG=$(otask Gone 2030-01-04T10:00:05Z 2030-01-05T10:00:00Z g1); RG1=$(orep 2030-01-05T09:00:00Z 2030-01-05T09:00:30Z "$TG")
chk "o12 a task with a due time"                    "$(post ingest/inventory "$RG1" | tail -1)" 200
RG2=$(orep 2030-01-05T11:30:00Z 2030-01-05T11:30:30Z "")
chk "o12 a complete scan without it"                "$(post ingest/inventory "$RG2" | tail -1)" 200
TG2=$(otask Gone 2030-01-04T10:00:05Z 2030-01-06T10:00:00Z g1); RG3=$(orep 2030-01-05T12:00:00Z 2030-01-05T12:00:30Z "$TG2")
chk "o12 back again"                                "$(post ingest/inventory "$RG3" | tail -1)" 200
chk "o12 starts fresh, not overdue from before"     "$(due_of Gone)" "ok 2030-01-06T10:00:00"
unset OSRV

# --- key roles ---
INGEST_KEY=${INGEST_KEY:-}; DASHBOARD_KEY=${DASHBOARD_KEY:-}
if [ -n "$INGEST_KEY" ] && [ -n "$DASHBOARD_KEY" ]; then
  OK_INV='{"server":"WIN-SMOKE04","agentVersion":"0.2.0","sentUtc":"2026-12-03T10:00:00Z","historyLogEnabled":false,"tasks":[]}'
  chk "k1 ingest key cannot read"        "$(code -H "X-Api-Key: $INGEST_KEY" $BASE/api/servers)" 401
  chk "k2 dashboard key cannot ingest"   "$(code -X POST -H "X-Api-Key: $DASHBOARD_KEY" -H "$J" -d "$OK_INV" $BASE/api/ingest/inventory)" 401
  chk "k2 and nothing was applied"       "$(get servers | jq '[.[] | select(.name=="WIN-SMOKE04")] | length')" 0
  chk "k3 ingest key can ingest"         "$(code -X POST -H "X-Api-Key: $INGEST_KEY" -H "$J" -d "$OK_INV" $BASE/api/ingest/inventory)" 200
  chk "k3 dashboard key can read"        "$(code -H "X-Api-Key: $DASHBOARD_KEY" $BASE/api/servers)" 200
  chk "k4 legacy key still reads"        "$(code -H "X-Api-Key: $KEY" $BASE/api/servers)" 200
  chk "k4 legacy key still ingests"      "$(code -X POST -H "X-Api-Key: $KEY" -H "$J" -d "$OK_INV" $BASE/api/ingest/inventory)" 200
  chk "k5 trailing space in header"      "$(code -H "X-Api-Key: $DASHBOARD_KEY " $BASE/api/servers)" 200
  chk "k6 bad json without key is 401"   "$(code -X POST -H "$J" -d '{not json' $BASE/api/ingest/events)" 401
  chk "k6 bad json with key is 400"      "$(code -X POST -H "X-Api-Key: $INGEST_KEY" -H "$J" -d '{not json' $BASE/api/ingest/events)" 400
fi

echo "SUMMARY: pass=$pass fail=$fail"
[ "$fail" -eq 0 ]
