#!/usr/bin/env bash
# One-time Entra setup for the admin page (plan 7.1). Creates, or brings up to date, two single-tenant app
# registrations in the tenant you are signed in to, and assigns you the admin role:
#   "PastFix API"        Application ID URI api://<client id>, scope Admin.Read, app role PastFix.Admin (users),
#                        access token version 2, "assignment required" on its enterprise application, and the SPA
#                        pre-authorized for the scope (so signing in asks for no consent), as is the Azure CLI, so
#                        cost-report.sh can get a token with `az account get-access-token` (Entra issues one only to an
#                        assigned user, and the API also checks the role)
#   "PastFix Admin SPA"  SPA redirect URIs <web origin>/admin and http://localhost:4200/admin, permission to the scope
# The display names are per tenant, not per environment: one tenant holds one set of the two registrations.
# It is safe to run again: it finds the apps by name and sets them to the state above. It creates no secret (a SPA and
# a bearer-token API need none). It uses `az ad` and `az rest` (Microsoft Graph) only, and changes nothing in Azure.
# The registrations live outside the resource group and survive `azd down`.
#
# Usage: entra-admin-apps.sh <azd environment name> [--swa-host <host>]
#   e.g. entra-admin-apps.sh pastfix-prod
# The web host (e.g. swa-pastfix-prod.azurestaticapps.net) is read from the azd environment (SWA_HOSTNAME, known after
# `azd provision`). Before that it is not known: the script then registers only the localhost redirect URI and says
# so; run it again after provisioning (or pass --swa-host) to add the web one.
# Needs `az login` as a user who may create app registrations and assign app roles (an Application Administrator, or
# the owner of a personal tenant). At the end it prints the values for `azd env set` and GitHub variables.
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
  echo "entra-admin-apps.sh: $*" >&2
  exit 1
}

env_name=""
swa_host=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --swa-host)
      [[ $# -ge 2 && -n "$2" ]] || { echo "entra-admin-apps.sh: --swa-host needs a value" >&2; exit 2; }
      swa_host="$2"
      shift 2
      ;;
    -*)
      echo "entra-admin-apps.sh: unknown option '$1'" >&2
      exit 2
      ;;
    *)
      [[ -z "$env_name" ]] || { echo "entra-admin-apps.sh: only one environment name" >&2; exit 2; }
      env_name="$1"
      shift
      ;;
  esac
done
if [[ -z "$env_name" ]]; then
  usage
  exit 2
fi
[[ "$env_name" =~ ^[A-Za-z0-9][A-Za-z0-9-]{0,63}$ ]] || { echo "entra-admin-apps.sh: the environment name may have only letters, digits and hyphens" >&2; exit 2; }
command -v az > /dev/null || fail "the Azure CLI (az) is required"
command -v jq > /dev/null || fail "jq is required"
command -v uuidgen > /dev/null || fail "uuidgen is required"

host_pattern='^[A-Za-z0-9.-]+$'
if [[ -z "$swa_host" ]] && command -v azd > /dev/null; then
  from_azd="$(azd env get-value SWA_HOSTNAME --environment "$env_name" 2> /dev/null || true)"
  from_azd="${from_azd#https://}"
  from_azd="${from_azd%/}"
  # An error message or other text from azd is not a host: treat it as unknown.
  if [[ "$from_azd" =~ $host_pattern ]]; then
    swa_host="$from_azd"
  fi
fi
swa_host="${swa_host#https://}"
swa_host="${swa_host%/}"
if [[ -n "$swa_host" && ! "$swa_host" =~ $host_pattern ]]; then
  fail "the web host looks wrong: '$swa_host'"
fi

graph="https://graph.microsoft.com/v1.0"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# patch <path> <json>: PATCH to Graph with the body in a file (no quoting problems, nothing in the process list).
patch() {
  printf '%s' "$2" > "$work/body.json"
  az rest --method PATCH --url "$graph$1" --headers "Content-Type=application/json" --body "@$work/body.json" --output none
}

tenant_id="$(az account show --query tenantId -o tsv)"
user_id="$(az ad signed-in-user show --query id -o tsv)"
[[ -n "$tenant_id" && -n "$user_id" ]] || fail "could not read the tenant and your user: run az login first"

# find_app <display name>: the object ID of the one app registration with exactly that name, or nothing.
find_app() {
  local rows count
  rows="$(az ad app list --display-name "$1" --query "[?displayName=='$1'].[id, appId]" -o tsv)"
  count="$(grep -c . <<< "$rows" || true)"
  [[ "$count" -le 1 ]] || fail "more than one app registration is named '$1'; delete the extras and run again"
  printf '%s' "$rows"
}

# ensure_app <display name>: prints "<object id> <app id>", creating the registration when it does not exist.
ensure_app() {
  local found
  found="$(find_app "$1")"
  if [[ -z "$found" ]]; then
    # A one-object query prints one value per line in tsv, so join them on one line.
    az ad app create --display-name "$1" --sign-in-audience AzureADMyOrg --query "join(' ', [id, appId])" -o tsv
  else
    tr '\t' ' ' <<< "$found"
  fi
}

# ensure_sp <app id>: the object ID of the app's service principal (enterprise application), created when missing.
ensure_sp() {
  local id
  id="$(az ad sp list --filter "appId eq '$1'" --query "[0].id" -o tsv)"
  if [[ -z "$id" ]]; then
    id="$(az ad sp create --id "$1" --query id -o tsv)"
  fi
  printf '%s' "$id"
}

read -r api_obj api_app < <(ensure_app "PastFix API")
read -r spa_obj spa_app < <(ensure_app "PastFix Admin SPA")
[[ -n "$api_obj" && -n "$api_app" && -n "$spa_obj" && -n "$spa_app" ]] || fail "could not create or find the app registrations"

# Reuse the scope's and the role's IDs when they exist, so a second run changes nothing.
existing="$(az rest --method GET --url "$graph/applications/$api_obj?\$select=api,appRoles" --output json)"
scope_id="$(jq -r '[.api.oauth2PermissionScopes[]? | select(.value == "Admin.Read") | .id][0] // empty' <<< "$existing")"
role_id="$(jq -r '[.appRoles[]? | select(.value == "PastFix.Admin") | .id][0] // empty' <<< "$existing")"
[[ -n "$scope_id" ]] || scope_id="$(uuidgen | tr '[:upper:]' '[:lower:]')"
[[ -n "$role_id" ]] || role_id="$(uuidgen | tr '[:upper:]' '[:lower:]')"

api_body="$(jq -n --arg app "$api_app" --arg spa "$spa_app" --arg scope "$scope_id" --arg role "$role_id" '{
  identifierUris: ["api://" + $app],
  api: {
    requestedAccessTokenVersion: 2,
    oauth2PermissionScopes: [{
      id: $scope, value: "Admin.Read", type: "User", isEnabled: true,
      adminConsentDisplayName: "Read the PastFix admin usage",
      adminConsentDescription: "Lets the app read the PastFix usage and cost figures as the signed-in admin.",
      userConsentDisplayName: "Read the PastFix admin usage",
      userConsentDescription: "Lets the app read the PastFix usage and cost figures for you."
    }]
  },
  appRoles: [{
    id: $role, value: "PastFix.Admin", displayName: "PastFix admin", isEnabled: true,
    allowedMemberTypes: ["User"], description: "Can read the PastFix admin usage page."
  }]
}')"
patch "/applications/$api_obj" "$api_body"
# Graph refuses to pre-authorize a scope created in the same request, so the SPA (and the Azure CLI, Microsoft's
# well-known client ID, for cost-report.sh) are pre-authorized in a second one. The whole api object again (with the
# scope, which now exists), so nothing in it is dropped.
azure_cli_app="04b07795-8ddb-461a-bbee-02f9e1bf7b46"
preauth_body="$(jq --arg spa "$spa_app" --arg cli "$azure_cli_app" --arg scope "$scope_id" \
  '{ api: (.api + { preAuthorizedApplications: [
      { appId: $spa, delegatedPermissionIds: [$scope] },
      { appId: $cli, delegatedPermissionIds: [$scope] }
    ] }) }' <<< "$api_body")"
patch "/applications/$api_obj" "$preauth_body"

# Never shrink the list: what is registered already (e.g. the web URI from an earlier run) is kept.
current="$(az rest --method GET --url "$graph/applications/$spa_obj?\$select=spa" --output json | jq -c '[.spa.redirectUris[]?]')"
wanted='["http://localhost:4200/admin"]'
if [[ -n "$swa_host" ]]; then
  wanted="$(jq -n --arg h "https://$swa_host/admin" '[$h, "http://localhost:4200/admin"]')"
fi
redirects="$(jq -c -n --argjson a "$current" --argjson b "$wanted" '$a + $b | unique')"
spa_body="$(jq -n --arg api "$api_app" --arg scope "$scope_id" --argjson redirects "$redirects" '{
  spa: { redirectUris: $redirects },
  requiredResourceAccess: [{ resourceAppId: $api, resourceAccess: [{ id: $scope, type: "Scope" }] }]
}')"
patch "/applications/$spa_obj" "$spa_body"

api_sp="$(ensure_sp "$api_app")"
ensure_sp "$spa_app" > /dev/null
# "Assignment required": only users with a role on the enterprise application can get a token.
patch "/servicePrincipals/$api_sp" '{"appRoleAssignmentRequired": true}'

assigned="$(az rest --method GET --url "$graph/servicePrincipals/$api_sp/appRoleAssignedTo" --output json \
  | jq -r --arg user "$user_id" --arg role "$role_id" '[.value[]? | select(.principalId == $user and .appRoleId == $role)] | length')"
if [[ "$assigned" == "0" ]]; then
  assignment="$(jq -n --arg user "$user_id" --arg sp "$api_sp" --arg role "$role_id" '{ principalId: $user, resourceId: $sp, appRoleId: $role }')"
  printf '%s' "$assignment" > "$work/assign.json"
  az rest --method POST --url "$graph/servicePrincipals/$api_sp/appRoleAssignedTo" \
    --headers "Content-Type=application/json" --body "@$work/assign.json" --output none
  echo "Assigned PastFix.Admin to your account." >&2
else
  echo "Your account already has PastFix.Admin." >&2
fi

if ! jq -e 'any(.[]; startswith("https://"))' <<< "$redirects" > /dev/null; then
  echo "Note: the web host is not known yet, so only the localhost redirect URI is registered." >&2
  echo "      After 'azd provision', run this again (it finds SWA_HOSTNAME) to add the web one." >&2
fi

cat << VALUES

Done. None of these values is a secret. The admin object ID is yours, and the page's access check uses it.

  azd env set ADMIN_TENANT_ID $tenant_id --environment $env_name
  azd env set ADMIN_SPA_CLIENT_ID $spa_app --environment $env_name
  azd env set ADMIN_API_CLIENT_ID $api_app --environment $env_name
  azd env set ADMIN_OBJECT_ID $user_id --environment $env_name

  gh variable set ADMIN_TENANT_ID --env production --body $tenant_id
  gh variable set ADMIN_SPA_CLIENT_ID --env production --body $spa_app
  gh variable set ADMIN_API_CLIENT_ID --env production --body $api_app

All three ADMIN_* client values go to azd: its web build (write-web-config.sh) needs the tenant and both client IDs, or none.
Then run 'azd provision' (it sets the API's Admin__* settings) and 'azd deploy', or merge or re-run the deploy job (it writes the page's config).
VALUES
