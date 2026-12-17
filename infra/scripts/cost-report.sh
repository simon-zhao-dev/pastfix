#!/usr/bin/env bash
# The measured period's cost and usage, as a Markdown table on stdout (plan 12.2), from the admin usage API.
# Cost per question uses answered questions (completed and not refused) and, next to it, all asked questions.
# Idle days are included: they cost nothing, which is the point. Reads only.
#
# Usage: cost-report.sh <from> <to> --api-origin <https://host> --api-client-id <guid>
#   <from> and <to> are UTC dates (YYYY-MM-DD), inclusive, within the last 90 days.
#   e.g. cost-report.sh 2026-12-01 2026-12-31 --api-origin https://app-pastfix-prod.azurewebsites.net \
#          --api-client-id 00000000-0000-0000-0000-000000000000
# The API origin and client ID can also come from API_BASE_URL and ADMIN_API_CLIENT_ID.
# The access token comes from `az account get-access-token --resource api://<api client id>` (you must be signed in
# with `az login`), or from the environment variable named by --token-env (default PASTFIX_ADMIN_TOKEN) when it is set;
# use that if the Azure CLI is not allowed to sign in to the admin API. The token is never printed.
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
  echo "cost-report.sh: $*" >&2
  exit 2
}

from=""
to=""
api="${API_BASE_URL:-}"
client_id="${ADMIN_API_CLIENT_ID:-}"
token_env="PASTFIX_ADMIN_TOKEN"
positional=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --api-origin | --api-client-id | --token-env)
      [[ $# -ge 2 && -n "$2" ]] || fail "$1 needs a value"
      case "$1" in
        --api-origin) api="$2" ;;
        --api-client-id) client_id="$2" ;;
        --token-env) token_env="$2" ;;
      esac
      shift 2
      ;;
    -*) fail "unknown option '$1'" ;;
    *)
      positional+=("$1")
      shift
      ;;
  esac
done
[[ ${#positional[@]} -eq 2 ]] || { usage; fail "expected <from> <to>"; }
from="${positional[0]}"
to="${positional[1]}"

date_pattern='^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
[[ "$from" =~ $date_pattern && "$to" =~ $date_pattern ]] || fail "dates must be YYYY-MM-DD, got '$from' and '$to'"
api="${api%/}"
[[ "$api" =~ ^https://[A-Za-z0-9.-]+(:[0-9]+)?$ ]] || fail "give --api-origin https://host (no path)"
guid='^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$'
[[ "$client_id" =~ $guid ]] || fail "give --api-client-id as a GUID"
[[ "$token_env" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || fail "--token-env must be an environment variable name"
command -v jq > /dev/null || fail "jq is required"
command -v curl > /dev/null || fail "curl is required"
command -v perl > /dev/null || fail "perl is required (for date arithmetic)"

# Whole days from the first date to the second, validating both as real dates.
days_between() {
  perl -MTime::Local=timegm -e '
    my @d;
    for (@ARGV) {
      my ($y, $m, $dd) = split /-/;
      my $t = eval { timegm(0, 0, 0, $dd, $m - 1, $y) };
      exit 3 if !defined $t || sprintf("%04d-%02d-%02d", (gmtime $t)[5] + 1900, (gmtime $t)[4] + 1, (gmtime $t)[3]) ne $_;
      push @d, $t;
    }
    print int(($d[1] - $d[0]) / 86400);
  ' "$1" "$2"
}

today="$(date -u +%F)"
span="$(days_between "$from" "$to")" || fail "not a real date: '$from' or '$to'"
[[ "$span" -ge 0 ]] || fail "<from> must not be after <to>"
back="$(days_between "$from" "$today")" || fail "cannot read today's date"
[[ "$back" -ge "$(days_between "$to" "$today")" && "$(days_between "$to" "$today")" -ge 0 ]] || fail "<to> must not be in the future (today is $today UTC)"
days=$((back + 1))
[[ "$days" -le 90 ]] || fail "the admin API keeps 90 days; $from is $back days ago"

token="${!token_env:-}"
if [[ -z "$token" ]]; then
  token="$(az account get-access-token --resource "api://$client_id" --query accessToken -o tsv)" \
    || fail "az could not get a token for api://$client_id; sign in with az login, or set $token_env"
fi
[[ -n "$token" ]] || fail "no access token"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
# The token goes in through a config on stdin, so it is never in the process list.
status="$(printf 'header = "Authorization: Bearer %s"\n' "$token" \
  | curl -sS --max-time 120 --config - -o "$work/usage.json" -w '%{http_code}' "$api/api/admin/usage?days=$days")" \
  || fail "the request failed"
[[ "$status" == "200" ]] || fail "the admin usage API answered $status (401/403: wrong account or token; 503: an update is pending)"

jq -r --arg from "$from" --arg to "$to" --arg today "$today" '
  def usd($v):
    if $v == null then "n/a"
    else ($v * 1000000 | round) as $n | "$" + ($n / 1000000 | floor | tostring) + "." + (("000000" + (($n % 1000000) | tostring))[-6:])
    end;
  def pct($v; $limit): if $limit > 0 then ($v * 1000 / $limit | round / 10 | tostring) + "%" else "n/a" end;
  [.days[] | select(.day >= $from and .day <= $to)] as $d
  | ($d | map(.answers) | add // 0) as $answers
  | ($d | map(.answered) | add // 0) as $answered
  | ($d | map(.costUsd) | add // 0) as $cost
  | .today.cpuLimitMs as $cpuLimit
  | .today.bytesLimit as $byteLimit
  | "## Cost report, \($from) to \($to) (UTC)\n",
    "| Measure | Value |",
    "| --- | --- |",
    "| Days in the period | \($d | length) |",
    "| Days with no answers | \($d | map(select(.answers == 0)) | length) |",
    "| Model cost | \(usd($cost)) |",
    "| Questions asked (answers started) | \($answers) |",
    "| Answered (completed, not refused) | \($answered) |",
    "| Refused | \($d | map(.refused) | add // 0) |",
    "| Failed | \($d | map(.failed) | add // 0) |",
    "| Cancelled | \($d | map(.cancelled) | add // 0) |",
    "| Abandoned | \($d | map(.abandoned) | add // 0) |",
    "| Cost per answered question | \(if $answered == 0 then "n/a" else usd($cost / $answered) end) |",
    "| Cost per asked question | \(if $answers == 0 then "n/a" else usd($cost / $answers) end) |",
    "| Keyword / hybrid answers | \($d | map(.keywordAnswers) | add // 0) / \($d | map(.hybridAnswers) | add // 0) |",
    "| Requests turned away | \($d | map(.rejected) | add // 0) |",
    "| Other clients'"'"' ticket IDs removed from prose | \($d | map(.idsRemoved) | add // 0) |",
    "| Peak daily CPU time | \(($d | map(.cpuMs) | max // 0) / 1000 | round)s of \($cpuLimit / 1000)s (\(pct($d | map(.cpuMs) | max // 0; $cpuLimit))) |",
    "| Peak daily bytes out | \(($d | map(.bytesOut) | max // 0)) of \($byteLimit) (\(pct($d | map(.bytesOut) | max // 0; $byteLimit))) |",
    "| Days at or above the guard (80% of either quota) | \($d | map(select((.cpuMs >= $cpuLimit * 0.8) or (.bytesOut >= $byteLimit * 0.8))) | length) |",
    "",
    "### By client\n",
    "| Client | Questions | Answered | Refused | Failed | Cost | Cost per answered |",
    "| --- | --- | --- | --- | --- | --- | --- |",
    (.clients[] | "| \(.clientId) | \(.answers) | \(.answered) | \(.refused) | \(.failed) | \(usd(.costUsd)) | \(usd(.costPerAnswer)) |"),
    "",
    "Client figures cover the last \(.days | length) days up to \($today), not only the period above."
' "$work/usage.json"
