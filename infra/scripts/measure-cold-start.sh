#!/usr/bin/env bash
# Measures the cold start of the demo (plan 8.1). For each run it waits without sending a request, so App Service F1
# can unload the app, then times GET /api/health from the first attempt until it answers 200. Prints one line per run
# (with the UTC time of its first request), then the median and the worst. Nothing about visitors is recorded: only
# the wall times.
# F1 is documented to unload after 20 idle minutes, but its health-check pings can keep it loaded much longer: on
# December 18, 2026, three runs after 21 idle minutes found no restart at all, and on December 21 neither did three
# runs after 6 hours (--wait 360). So use --verify, which checks the app's logs for a start during each run and leaves
# warm runs out of the median, and expect warm runs while the health check is on.
# Run it from a machine that stays awake, and send no other request to the app meanwhile.
#
# Usage: measure-cold-start.sh <api origin> <runs> [--wait <minutes>] [--verify <resource group>] [--csv <file>]
#   e.g. measure-cold-start.sh https://app-pastfix-prod.azurewebsites.net 3 --wait 360 --verify rg-pastfix-prod
#   --wait <minutes>   idle time before each run, 1 to 1440 (default 21)
#   --verify <group>   after the last run, download the web app's logs (needs az login with read access to the
#                      group) and count a run as cold only if "Application started" is logged between its first
#                      request and its 200, allowing 5 s of clock difference; median and worst cover cold runs only
#   --csv <file>       also write run,first_request_utc,seconds,start (cold, warm or unverified)
# Setting COLD_START_WAIT_SECONDS replaces the wait (for testing the script itself; a short wait does not measure a
# cold start).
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

[[ $# -ge 2 ]] || { usage; fail "expected <api origin> <runs> [--wait <minutes>] [--verify <resource group>] [--csv <file>]"; }
api="${1%/}"
runs="$2"
shift 2
wait_minutes=21
group=""
csv=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --wait | --verify | --csv)
      [[ $# -ge 2 && -n "$2" ]] || fail "$1 needs a value"
      case "$1" in
        --wait) wait_minutes="$2" ;;
        --verify) group="$2" ;;
        --csv) csv="$2" ;;
      esac
      shift 2
      ;;
    *) fail "unknown option '$1'" ;;
  esac
done
[[ "$api" =~ ^https://([A-Za-z0-9.-]+)(:[0-9]+)?$ ]] || fail "the API origin must be https://host (no path), got '$api'"
host="${BASH_REMATCH[1]}"
[[ "$runs" =~ ^[0-9]+$ && "$runs" -ge 1 && "$runs" -le 50 ]] || fail "runs must be a whole number from 1 to 50, got '$runs'"
[[ "$wait_minutes" =~ ^[0-9]+$ && "$wait_minutes" -ge 1 && "$wait_minutes" -le 1440 ]] \
  || fail "--wait must be a whole number of minutes from 1 to 1440, got '$wait_minutes'"

wait_seconds="${COLD_START_WAIT_SECONDS:-$((wait_minutes * 60))}"
[[ "$wait_seconds" =~ ^[0-9]+$ ]] || fail "COLD_START_WAIT_SECONDS must be a whole number"
command -v curl > /dev/null || fail "curl is required"
command -v perl > /dev/null || fail "perl is required (for sub-second timing)"

# Before hours of waiting: with --verify, find the web app now, so a typo or an expired sign-in fails at once.
app=""
if [[ -n "$group" ]]; then
  command -v az > /dev/null || fail "--verify needs the Azure CLI"
  command -v unzip > /dev/null || fail "--verify needs unzip"
  app="$(az webapp list --resource-group "$group" --query "[?defaultHostName=='$host'].name | [0]" -o tsv)" \
    || fail "could not list the web apps in '$group' (az login?)"
  [[ -n "$app" ]] || fail "no web app in '$group' serves $host"
fi

now() { perl -MTime::HiRes=time -e 'printf "%.3f\n", time'; }
utc() { perl -MPOSIX=strftime -e 'my $t = shift; printf "%s.%03dZ", strftime("%Y-%m-%dT%H:%M:%S", gmtime($t)), ($t - int($t)) * 1000' "$1"; }

# One run's timing: tries /api/health until it answers 200 (a cold app may time out or answer 502/503 first), for at
# most 5 minutes. Prints "<first attempt epoch> <seconds to the 200>", or fails.
time_until_healthy() {
  local start deadline status
  start="$(now)"
  deadline="$(perl -e "print $start + 300")"
  while :; do
    status="$(curl -s -o /dev/null --max-time 60 -w '%{http_code}' "$api/api/health" || true)"
    if [[ "$status" == "200" ]]; then
      perl -e "printf '%.3f %.3f', $start, $(now) - $start"
      return 0
    fi
    if [[ "$(perl -e "print $(now) > $deadline ? 1 : 0")" == "1" ]]; then
      return 1
    fi
    sleep 1
  done
}

# Prints the epoch of every "Application started" line in the app's downloaded logs, one per line. Not the scm site's:
# Kudu, which the log download itself starts, logs the same line. Lines start with an ISO time, e.g.
# 2026-12-19T20:07:46.3946759Z or 2026-12-19T20:07:46.3946759+00:00 ContainerStream: ...
app_starts() {
  find "$1" -type f -name '*.log' ! -name '*scm*' -print0 | xargs -0 cat | perl -MTime::Local=timegm -ne '
    next unless /Application started/;
    next unless /^(\d{4})-(\d\d)-(\d\d)T(\d\d):(\d\d):(\d\d)(\.\d+)?(?:Z|\+00:00)/;
    printf "%.3f\n", timegm($6, $5, $4, $3, $2 - 1, $1) + ($7 || 0);' | sort -un
}

firsts=()
times=()
for ((run = 1; run <= runs; run++)); do
  echo "Run $run of $runs: waiting $wait_seconds s with no requests..." >&2
  sleep "$wait_seconds"
  if result="$(time_until_healthy)"; then
    read -r first seconds <<< "$result"
    echo "run $run: $seconds s (first request $(utc "$first"))"
    firsts+=("$first")
    times+=("$seconds")
  else
    echo "run $run: no 200 within 300 s" >&2
    exit 1
  fi
done

starts=()
if [[ -n "$app" ]]; then
  work="$(mktemp -d)"
  trap 'rm -rf "$work"' EXIT
  echo "Downloading the logs of $app to check each run..." >&2
  az webapp log download --resource-group "$group" --name "$app" --log-file "$work/logs.zip" -o none 2> /dev/null \
    || fail "could not download the logs of $app"
  unzip -q -o "$work/logs.zip" -d "$work/logs"
  while IFS= read -r line; do [[ -n "$line" ]] && starts+=("$line"); done < <(app_starts "$work/logs")
fi

[[ -z "$csv" ]] || echo "run,first_request_utc,seconds,start" > "$csv"
measured=()
for ((i = 0; i < runs; i++)); do
  kind="unverified"
  if [[ -n "$app" ]]; then
    kind="warm"
    end="$(perl -e "print ${firsts[i]} + ${times[i]}")"
    for s in ${starts[@]+"${starts[@]}"}; do
      if [[ "$(perl -e "print $s >= ${firsts[i]} - 5 && $s <= $end + 5 ? 1 : 0")" == "1" ]]; then
        kind="cold"
        break
      fi
    done
    echo "run $((i + 1)): $kind"
  fi
  [[ -z "$csv" ]] || echo "$((i + 1)),$(utc "${firsts[i]}"),${times[i]},$kind" >> "$csv"
  [[ "$kind" == "warm" ]] || measured+=("${times[i]}")
done

if [[ -z "$app" ]]; then
  echo "Not verified: without --verify a run may have found the app still loaded." >&2
fi
count="${#measured[@]}"
if [[ "$count" -eq 0 ]]; then
  echo "runs: 0 cold of $runs (the app never unloaded: try a longer --wait)"
  exit 1
fi
sorted="$(printf '%s\n' "${measured[@]}" | sort -n)"
median="$(awk -v n="$count" '{ v[NR] = $1 } END { if (n % 2) printf "%.3f", v[(n + 1) / 2]; else printf "%.3f", (v[n / 2] + v[n / 2 + 1]) / 2 }' <<< "$sorted")"
worst="$(tail -n 1 <<< "$sorted")"
if [[ -n "$app" ]]; then
  echo "runs: $count cold of $runs"
else
  echo "runs: $count"
fi
echo "median: $median s"
echo "worst: $worst s"
