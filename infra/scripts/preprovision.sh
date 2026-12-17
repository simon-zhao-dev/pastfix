#!/usr/bin/env bash
# azd preprovision hook: records whether the web app exists yet (SERVICE_API_RESOURCE_EXISTS, the Bicep parameter
# webAppExists). When it does, Bicep reads its current app settings and merges them, so the settings set by hand and
# by the workflows survive a provision (4.2). Fails closed: every az call is checked and the answer must be exactly
# true or false, because a wrong "false" would replace the whole set. The subscription is azd's, never az's default.
set -euo pipefail

: "${AZURE_ENV_NAME:?run this through azd (azd provision)}"
: "${AZURE_SUBSCRIPTION_ID:?run this through azd (azd provision)}"
rg="rg-$AZURE_ENV_NAME"
app="app-$AZURE_ENV_NAME"

group_exists="$(az group exists --name "$rg" --subscription "$AZURE_SUBSCRIPTION_ID")"
case "$group_exists" in
  true)
    count="$(az webapp list --resource-group "$rg" --subscription "$AZURE_SUBSCRIPTION_ID" \
      --query "length([?name=='$app'])" -o tsv)"
    case "$count" in
      1) exists=true ;;
      0) exists=false ;;
      *) echo "preprovision: unexpected web app count '$count' in $rg" >&2; exit 1 ;;
    esac
    ;;
  false) exists=false ;;
  *) echo "preprovision: unexpected answer '$group_exists' from az group exists" >&2; exit 1 ;;
esac

azd env set SERVICE_API_RESOURCE_EXISTS "$exists"
echo "Web app $app exists: $exists"
