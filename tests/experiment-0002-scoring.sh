#!/usr/bin/env bash
# Runs the "Evaluate all lanes" step of percepta-experiment-0002.yml against a stand-in evaluator.
# A lane without a verdict must be reported as not evaluated, never scored as a failed implementation.
# Needs bash and python3; starts no browser, .NET runtime or model service.
set -euo pipefail

root="$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)"
workflow="$root/.github/workflows/percepta-experiment-0002.yml"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir "$work/bin"

python3 -I - "$workflow" > "$work/step.sh" <<'PY'
import sys, textwrap
with open(sys.argv[1], encoding="utf-8") as handle:
    step = handle.read().split("- name: Evaluate all lanes\n", 1)[1].split("\n      - name:", 1)[0]
print(textwrap.dedent(step.split("run: |\n", 1)[1]))
PY

# CONTROL selects what the evaluator does for the control lanes; treatment lanes always pass.
cat > "$work/bin/dotnet" <<'STUB'
#!/usr/bin/env bash
case "$*" in *lanes/control-*) outcome="$CONTROL" ;; *) outcome=passed ;; esac
while [ "$1" != --out ]; do shift; done
report() { printf '{"complete": %s, "results": [{"kind": "structural", "required": true, "status": "%s"}, {"kind": "visual-regression", "required": false, "status": "Unavailable"}]}' "$1" "$2" > "$out"; }
out="$2"
case "$outcome" in
  passed) report true Passed ;;
  failed) report false Failed; exit 3 ;;
  unavailable) report false Unavailable; exit 3 ;;
  crashed) exit 134 ;;
esac
STUB
chmod +x "$work/bin/dotnet"

failures=0

# check CONTROL_OUTCOME EXPECTED_STEP_OUTCOME PYTHON_CONDITION_ON_RESULTS
check() {
  mkdir "$work/$1"
  set +e
  (cd "$work/$1" && CONTROL="$1" EXP_ROOT=lanes-root PATH="$work/bin:$PATH" \
    bash --noprofile --norc -eo pipefail "$work/step.sh") > "$work/$1/log" 2>&1
  code=$?
  set -e
  [ "$code" -eq 0 ] && step=success || step=failure

  if [ "$step" = "$2" ] && python3 -I - "$work/$1/artifacts/percepta/experiment-0002/results.json" "$3" <<'PY'
import json, sys
with open(sys.argv[1], encoding="utf-8") as handle:
    v = json.load(handle)
control = [row for row in v["rows"] if row["condition"] == "control"]
sys.exit(0 if eval(sys.argv[2]) else 1)
PY
  then
    echo "PASS control lanes $1"
  else
    echo "FAIL control lanes $1 (step $step, expected $2)"
    cat "$work/$1/log"
    failures=$((failures + 1))
  fi
}

counted='v["controlCount"] == 2 and v["treatmentFirstPassPasses"] == 2'
check passed success "$counted and v['controlFirstPassPasses'] == 2 and not v.get('unevaluatedLanes')"
check failed success "$counted and v['controlFirstPassPasses'] == 0 and not v.get('unevaluatedLanes')"
missing="$counted and v['controlFirstPassPasses'] is None and v['unevaluatedLanes'] == ['control-a', 'control-b'] and all(row['complete'] is None for row in control)"
check crashed failure "$missing"
check unavailable failure "$missing"

# The step fails when a lane was not evaluated; its results must still be uploaded.
if python3 -I - "$workflow" <<'PY'
import sys
with open(sys.argv[1], encoding="utf-8") as handle:
    upload = handle.read().split("- name: Upload experiment results\n", 1)[1]
sys.exit(0 if "if: always()" in upload else 1)
PY
then
  echo "PASS results are uploaded when a lane was not evaluated"
else
  echo "FAIL results are uploaded when a lane was not evaluated"
  failures=$((failures + 1))
fi

[ "$failures" -eq 0 ] || { echo "Experiment 0002 scoring: $failures failure(s)." >&2; exit 1; }
echo "Experiment 0002 scoring: all checks passed."
