#!/usr/bin/env bash
# Writes the two deploy-time files into the built Angular app (plan 4.1, 5.5):
#   config.json                the runtime settings the app reads at start (web/src/app/config/app-config.ts)
#   staticwebapp.config.json   the Static Web Apps headers (CSP with the API host) and the SPA navigation fallback
#
# Usage: write-web-config.sh <dist folder>, e.g. web/dist/pastfix-web/browser
# Settings, from the environment (azd's environment in the azd hook; variables in the deploy job):
#   API_BASE_URL         required: the API origin, e.g. https://app-pastfix-prod.azurewebsites.net
#   COLD_START_SECONDS   optional: the measured median cold start in seconds (8.1)
#   ADMIN_TENANT_ID, ADMIN_SPA_CLIENT_ID, ADMIN_API_CLIENT_ID
#                        optional, all three or none: the admin page's Entra settings; none turns the page off
#   TURNSTILE_SITE_KEY   the Turnstile widget's site key (not secret). Optional, unless REQUIRE_TURNSTILE_SITE_KEY=1
#   REQUIRE_TURNSTILE_SITE_KEY
#                        1 in the azd hook and the deploy job: Bicep turns Turnstile on for the demo's API, so a page
#                        without the widget would get a 403 on every question. Unset for the local CSP check.
set -euo pipefail

fail() {
  echo "write-web-config.sh: $*" >&2
  exit 1
}

dist="${1:-}"
[[ -n "$dist" ]] || fail "usage: write-web-config.sh <dist folder>"
[[ -f "$dist/index.html" ]] || fail "$dist/index.html not found: build the app first"

# Every value is checked against a strict pattern, so it can go into JSON (and the CSP) without escaping.
api="${API_BASE_URL:-}"
api="${api%/}"
[[ "$api" =~ ^https://[A-Za-z0-9.-]+(:[0-9]+)?$ ]] || fail "API_BASE_URL must be an https origin (no path), got '$api'"

cold_start="null"
if [[ -n "${COLD_START_SECONDS:-}" ]]; then
  [[ "$COLD_START_SECONDS" =~ ^[0-9]+(\.[0-9]+)?$ ]] || fail "COLD_START_SECONDS must be a number, got '$COLD_START_SECONDS'"
  cold_start="$COLD_START_SECONDS"
fi

guid='^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$'
tenant="${ADMIN_TENANT_ID:-}"
spa="${ADMIN_SPA_CLIENT_ID:-}"
api_client="${ADMIN_API_CLIENT_ID:-}"
admin="null"
if [[ -n "$tenant" || -n "$spa" || -n "$api_client" ]]; then
  [[ -n "$tenant" && -n "$spa" && -n "$api_client" ]] \
    || fail "set all three of ADMIN_TENANT_ID, ADMIN_SPA_CLIENT_ID and ADMIN_API_CLIENT_ID, or none (admin page off)"
  for value in "$tenant" "$spa" "$api_client"; do
    [[ "$value" =~ $guid ]] || fail "the admin settings must be GUIDs, got '$value'"
  done
  admin="{ \"tenantId\": \"$tenant\", \"clientId\": \"$spa\", \"apiScope\": \"api://$api_client/Admin.Read\" }"
fi

turnstile="null"
if [[ -z "${TURNSTILE_SITE_KEY:-}" && "${REQUIRE_TURNSTILE_SITE_KEY:-}" == "1" ]]; then
  fail "TURNSTILE_SITE_KEY is not set, but the demo's API needs a Turnstile token for every answer. Create the widget for the static web app's host name, then 'azd env set TURNSTILE_SITE_KEY <site key>' (azd) or set the GitHub variable TURNSTILE_SITE_KEY (deploy job)"
fi
if [[ -n "${TURNSTILE_SITE_KEY:-}" ]]; then
  [[ "$TURNSTILE_SITE_KEY" =~ ^[A-Za-z0-9_-]+$ ]] || fail "TURNSTILE_SITE_KEY has unexpected characters"
  turnstile="\"$TURNSTILE_SITE_KEY\""
fi

cat > "$dist/config.json" <<JSON
{
  "apiBaseUrl": "$api",
  "coldStartSeconds": $cold_start,
  "admin": $admin,
  "turnstileSiteKey": $turnstile
}
JSON

# The CSP (5.5): the API and Entra for fetches, Turnstile's script and frame, Entra's frame (MSAL's silent renew).
# No inline script. Inline style is allowed: Angular injects component styles as <style> elements at runtime, without a
# nonce (web/csp/csp.spec.ts checks it in a browser). The navigation fallback serves index.html for app routes such as
# /admin, but not for files.
csp="default-src 'self'; script-src 'self' https://challenges.cloudflare.com; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'"
csp="$csp; connect-src 'self' $api https://login.microsoftonline.com; frame-src https://challenges.cloudflare.com https://login.microsoftonline.com"
csp="$csp; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'"

cat > "$dist/staticwebapp.config.json" <<JSON
{
  "navigationFallback": {
    "rewrite": "/index.html",
    "exclude": ["/*.{js,css,json,ico,png,svg,webp,woff,woff2,txt,map}"]
  },
  "globalHeaders": {
    "Content-Security-Policy": "$csp",
    "Strict-Transport-Security": "max-age=31536000; includeSubDomains",
    "X-Content-Type-Options": "nosniff",
    "Referrer-Policy": "no-referrer",
    "Permissions-Policy": "camera=(), microphone=(), geolocation=(), payment=(), usb=()"
  }
}
JSON

echo "Wrote $dist/config.json and $dist/staticwebapp.config.json (API $api)."
