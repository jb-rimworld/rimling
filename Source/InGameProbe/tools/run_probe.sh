#!/bin/bash
# Runs the Rimling in-game probe through JBFramework/tools/jbmod (isolated profile, invisible game, fake local server only).
# usage: run_probe.sh <label> <steps|all> [GAME_LANG]
set -u
HERE="$(cd "$(dirname "$0")/.." && pwd)"                 # .../Rimling/Source/InGameProbe
RIM="$(cd "$HERE/../.." && pwd)"                          # .../Rimling
JBMOD="$RIM/../JBFramework/tools/jbmod"
LABEL=${1:?label}; STEPS=${2:?steps}; LANGF=${3:-English}
S=/private/tmp/claude-501/hh_tests
PORT=18434; DEAD=18439
python3 "$HERE/tools/fake_ai_server.py" $PORT > "$S/rimling_fake_$LABEL.log" 2>&1 &
FAKE=$!
trap 'kill $FAKE 2>/dev/null' EXIT
sleep 1
export RIMLING_PROBE="$STEPS" RIMLING_PROBE_OUT="$S/rimling_probe_$LABEL.txt" RIMLING_PROBE_SHOTS="$S/rimling_shots_$LABEL" RIMLING_FAKE_PORT=$PORT RIMLING_DEAD_PORT=$DEAD
rm -rf "$RIMLING_PROBE_SHOTS"
export JB_CSPROJ="$RIM/Source/Rimling/Rimling.csproj" JB_MSBUILD_ARGS="-p:RimlingProbe=true" GAME_LANG="$LANGF"
"$JBMOD" Rimling plain ${TIMEOUT:-700}
echo "exit $?"; echo "--- probe result: $RIMLING_PROBE_OUT"; grep -c . "$RIMLING_PROBE_OUT"; grep -E "^(FAIL|RESULT)" "$RIMLING_PROBE_OUT"
