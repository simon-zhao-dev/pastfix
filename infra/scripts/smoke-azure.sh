#!/usr/bin/env bash
# Smoke test of the deployed demo (plan task 16). Asks no real question: it never sends a valid Turnstile token, so no
# model call is made and nothing is spent. Prints one line per check, PASS / FAIL / SKIP, and exits 1 on any FAIL.
#
# Usage: smoke-azure.sh <api origin> [<static web app origin>]
#   e.g. smoke-azure.sh https://app-pastfix-prod.azurewebsites.net https://swa-pastfix-prod.azurestaticapps.net
# With the second origin it also checks CORS from that origin and the web host's headers. Reads only, plus one POST
# that is refused (no token) and one oversized POST that is refused (413).
# Not covered here (task 16, by hand): the idle-database wake counter, SSE timing, /home persistence, request-info.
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

if [[ $# -lt 1 || $# -gt 2 ]]; then
  echo "smoke-azure.sh: expected 1 or 2 arguments" >&2
  usage
  exit 2
fi

origin_pattern='^https://[A-Za-z0-9.-]+(:[0-9]+)?$'
api="${1%/}"
swa="${2:-}"
swa="${swa%/}"
[[ "$api" =~ $origin_pattern ]] || { echo "smoke-azure.sh: the API origin must be https://host (no path), got '$api'" >&2; exit 2; }
if [[ -n "$swa" && ! "$swa" =~ $origin_pattern ]]; then
  echo "smoke-azure.sh: the web origin must be https://host (no path), got '$swa'" >&2
  exit 2
fi
command -v jq > /dev/null || { echo "smoke-azure.sh: jq is required" >&2; exit 2; }
command -v curl > /dev/null || { echo "smoke-azure.sh: curl is required" >&2; exit 2; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failures=0

pass() { printf 'PASS  %s\n' "$1"; }
skip() { printf 'SKIP  %s\n' "$1"; }
fail() { printf 'FAIL  %s\n' "$1"; failures=$((failures + 1)); }

# call <out prefix> <curl args...>: status code on stdout; body in <prefix>.body, headers in <prefix>.headers.
# A transport failure is status 000 (curl's own -w output). A cold start can take a while, so the time limit is generous.
call() {
  local prefix="$1"
  shift
  curl -sS --max-time 90 -o "$prefix.body" -D "$prefix.headers" -w '%{http_code}' "$@" 2> "$prefix.err" || true
}

# header <file> <name>: the value, lower-case name match, CR removed; empty when absent.
header() {
  local value
  value="$(grep -i "^$2:" "$1" | tail -n 1 | sed -e "s/^[^:]*: *//" -e 's/\r$//')" || true
  printf '%s' "$value"
}

# --- health -------------------------------------------------------------------------------------------------------
# The first call may meet a cold start right after a deploy: retry for up to 90 s. The other checks run once.
health_deadline=$((SECONDS + ${SMOKE_HEALTH_RETRY_SECONDS:-90}))
while :; do
  status="$(call "$work/health" "$api/api/health")"
  [[ "$status" == "200" || "$SECONDS" -ge "$health_deadline" ]] && break
  sleep "${SMOKE_HEALTH_RETRY_INTERVAL:-5}"
done
challenge="false"
answers="unknown"
pause_reason=""
if [[ "$status" == "200" ]] && jq -e '.status == "ok" and (.answers | type == "boolean")' "$work/health.body" > /dev/null 2>&1; then
  answers="$(jq -r '.answers' "$work/health.body")"
  pause_reason="$(jq -r '.pauseReason // empty' "$work/health.body")"
  pass "health: 200, status ok, answers=$answers, pausedUntil=$(jq -r '.pausedUntil' "$work/health.body"), pauseReason=${pause_reason:-none}, searchMode=$(jq -r '.searchMode' "$work/health.body")"
  challenge="$(jq -r '.challenge' "$work/health.body")"
else
  fail "health: expected 200 with status ok and an answers flag, got $status"
fi

clients="$(jq -r '.clients // empty' "$work/health.body" 2> /dev/null || true)"
if [[ "$clients" == "5" ]]; then
  pass "health: 5 clients"
else
  fail "health: expected 5 clients, got '${clients:-none}'"
fi

# --- a keyword search ---------------------------------------------------------------------------------------------
# The soft quota guard (daily-quota) stops search too, with a typed 503 until 00:00 UTC: that is the app working.
status="$(call "$work/search" -G --data-urlencode "q=printer" --data-urlencode "mode=keyword" "$api/api/clients/dental-clinic/runbooks/search")"
count="$(jq -r 'if type == "array" then length else -1 end' "$work/search.body" 2> /dev/null || echo -1)"
if [[ "$pause_reason" == "daily-quota" ]]; then
  type="$(jq -r '.type // empty' "$work/search.body" 2> /dev/null || true)"
  if [[ "$status" == "503" && "$type" == "urn:pastfix:problem:daily-quota" ]]; then
    pass "keyword search: 503 daily-quota while the demo rests"
  else
    fail "keyword search: health says daily-quota, so expected 503 urn:pastfix:problem:daily-quota, got $status '${type:-no type}'"
  fi
elif [[ "$status" == "200" && "$count" -gt 0 ]]; then
  pass "keyword search: 200 with $count results"
else
  fail "keyword search: expected 200 with results, got $status and $count results"
fi

# --- headers on the API -------------------------------------------------------------------------------------------
check_headers() { # <label> <file> <names...>
  local label="$1" file="$2" missing="" name
  shift 2
  for name in "$@"; do
    [[ -n "$(header "$file" "$name")" ]] || missing="$missing $name"
  done
  if [[ -z "$missing" ]]; then
    pass "$label: headers present ($*)"
  else
    fail "$label: missing headers:$missing"
  fi
}

h="$work/health.headers"
nosniff_ok=0
[[ "$(header "$h" x-content-type-options | tr '[:upper:]' '[:lower:]')" == "nosniff" ]] && nosniff_ok=1
if [[ "$nosniff_ok" == 1 ]]; then pass "API: X-Content-Type-Options nosniff"; else fail "API: X-Content-Type-Options is not nosniff"; fi
check_headers "API" "$h" referrer-policy content-security-policy strict-transport-security

# --- CORS ---------------------------------------------------------------------------------------------------------
if [[ -n "$swa" ]]; then
  call "$work/cors-ok" -X OPTIONS -H "Origin: $swa" -H "Access-Control-Request-Method: GET" "$api/api/clients" > /dev/null
  allowed="$(header "$work/cors-ok.headers" access-control-allow-origin)"
  if [[ "$allowed" == "$swa" ]]; then
    pass "CORS: allowed from $swa"
  else
    fail "CORS: expected Access-Control-Allow-Origin $swa, got '${allowed:-none}'"
  fi
fi
call "$work/cors-no" -X OPTIONS -H "Origin: https://evil.example" -H "Access-Control-Request-Method: GET" "$api/api/clients" > /dev/null
allowed="$(header "$work/cors-no.headers" access-control-allow-origin)"
if [[ -z "$allowed" ]]; then
  pass "CORS: not allowed from https://evil.example"
else
  fail "CORS: https://evil.example got Access-Control-Allow-Origin '$allowed'"
fi

# --- headers on the web host --------------------------------------------------------------------------------------
if [[ -n "$swa" ]]; then
  status="$(call "$work/swa" "$swa/")"
  if [[ "$status" == "200" ]]; then
    check_headers "web" "$work/swa.headers" content-security-policy strict-transport-security x-content-type-options referrer-policy permissions-policy
  else
    fail "web: expected 200 from $swa/, got $status"
  fi
else
  skip "web: no web origin given (CORS and web headers not checked)"
fi

# --- admin needs a token ------------------------------------------------------------------------------------------
status="$(call "$work/admin" "$api/api/admin/usage")"
if [[ "$status" == "401" ]]; then
  pass "admin: /api/admin/usage is 401 without a token"
else
  fail "admin: expected 401 without a token, got $status"
fi

# --- body size limit (16 KB) ---------------------------------------------------------------------------------------
head -c 17408 /dev/zero | tr '\0' 'a' > "$work/big.body"
status="$(call "$work/big" -X POST -H 'Content-Type: application/json' --data-binary "@$work/big.body" "$api/api/clients/dental-clinic/answers")"
if [[ "$status" == "413" ]]; then
  pass "limits: a 17 KB body is 413"
else
  fail "limits: expected 413 for a 17 KB body, got $status"
fi

# --- answers without a Turnstile token ----------------------------------------------------------------------------
# Answers legitimately paused (the daily cap, the quota guard, an update pending, the database paused) is not a failed
# deploy: the check is skipped and the reason printed.
if [[ "$answers" == "false" ]]; then
  skip "answers: paused or off (pauseReason=${pause_reason:-none; no reason means answers are not configured}), so the 403 check does not apply"
elif [[ "$challenge" == "true" ]]; then
  status="$(call "$work/answer" -X POST -H 'Content-Type: application/json' \
    --data '{"question":"How do I reset a password?"}' "$api/api/clients/dental-clinic/answers")"
  type="$(jq -r '.type // empty' "$work/answer.body" 2> /dev/null || true)"
  if [[ "$status" == "403" && "$type" == "urn:pastfix:problem:challenge" ]]; then
    pass "answers: 403 challenge without a Turnstile token"
  else
    fail "answers: expected 403 urn:pastfix:problem:challenge without a token, got $status '${type:-no type}'"
  fi
else
  skip "answers: health says challenge is not on, so the 403 check does not apply"
fi

if [[ "$failures" -gt 0 ]]; then
  echo "$failures check(s) failed." >&2
  exit 1
fi
echo "All checks passed."
