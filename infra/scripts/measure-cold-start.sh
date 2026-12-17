#!/usr/bin/env bash
# Measures the cold start of the demo (plan 8.1). For each run it waits 21 minutes without a request, so App Service
# F1 unloads the app (it does after 20 idle minutes), then times GET /api/health until it answers 200. Prints one line
# per run, then the median and the worst. Nothing about visitors is recorded: only the wall times.
# Takes about 21 minutes x runs; 10 runs is about 3.5 hours. Run it from a machine that stays awake, and send no other
# request to the app meanwhile.
#
# Usage: measure-cold-start.sh <api origin> <runs> [--csv <file>]
#   e.g. measure-cold-start.sh https://app-pastfix-prod.azurewebsites.net 10 --csv cold-starts.csv
# Setting COLD_START_WAIT_SECONDS replaces the 1260 s wait (for testing the script itself; a shorter wait does not
# measure a cold start).
set -euo pipefail

usage() {
  sed -n '2,/^set -/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//' >&2
}

for arg in "$@"; do
  if [[ "$arg" == "--help" || "$arg" == "-h" ]]; then
    usage
    exit 0
  fi
done

fail() {
  echo "measure-cold-start.sh: $*" >&2
  exit 2
}

[[ $# -eq 2 || $# -eq 4 ]] || { usage; fail "expected <api origin> <runs> [--csv <file>]"; }
api="${1%/}"
runs="$2"
csv=""
if [[ $# -eq 4 ]]; then
  [[ "$3" == "--csv" ]] || fail "unknown option '$3'"
  csv="$4"
  [[ -n "$csv" ]] || fail "--csv needs a file"
fi
[[ "$api" =~ ^https://[A-Za-z0-9.-]+(:[0-9]+)?$ ]] || fail "the API origin must be https://host (no path), got '$api'"
[[ "$runs" =~ ^[0-9]+$ && "$runs" -ge 1 && "$runs" -le 50 ]] || fail "runs must be a whole number from 1 to 50, got '$runs'"

wait_seconds="${COLD_START_WAIT_SECONDS:-1260}"
[[ "$wait_seconds" =~ ^[0-9]+$ ]] || fail "COLD_START_WAIT_SECONDS must be a whole number"
command -v curl > /dev/null || fail "curl is required"
command -v perl > /dev/null || fail "perl is required (for sub-second timing)"

now() { perl -MTime::HiRes=time -e 'printf "%.3f\n", time'; }

# One run's timing: tries /api/health until it answers 200 (a cold app may time out or answer 502/503 first), for at
# most 5 minutes. Prints the seconds from the first attempt to the 200, or fails.
time_until_healthy() {
  local start deadline status
  start="$(now)"
  deadline="$(perl -e "print $start + 300")"
  while :; do
    status="$(curl -s -o /dev/null --max-time 60 -w '%{http_code}' "$api/api/health" || true)"
    if [[ "$status" == "200" ]]; then
      perl -e "printf '%.3f', $(now) - $start"
      return 0
    fi
    if [[ "$(perl -e "print $(now) > $deadline ? 1 : 0")" == "1" ]]; then
      return 1
    fi
    sleep 1
  done
}

[[ -z "$csv" ]] || echo "run,seconds" > "$csv"
times=()
for ((run = 1; run <= runs; run++)); do
  echo "Run $run of $runs: waiting $wait_seconds s with no requests..." >&2
  sleep "$wait_seconds"
  if seconds="$(time_until_healthy)"; then
    echo "run $run: $seconds s"
    times+=("$seconds")
    [[ -z "$csv" ]] || echo "$run,$seconds" >> "$csv"
  else
    echo "run $run: no 200 within 300 s" >&2
    exit 1
  fi
done

sorted="$(printf '%s\n' "${times[@]}" | sort -n)"
count="${#times[@]}"
median="$(awk -v n="$count" '{ v[NR] = $1 } END { if (n % 2) printf "%.3f", v[(n + 1) / 2]; else printf "%.3f", (v[n / 2] + v[n / 2 + 1]) / 2 }' <<< "$sorted")"
worst="$(tail -n 1 <<< "$sorted")"
echo "runs: $count"
echo "median: $median s"
echo "worst: $worst s"
