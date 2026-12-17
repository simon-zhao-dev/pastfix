#!/usr/bin/env bash
# azd preprovision hook: records whether the web app exists yet (SERVICE_API_RESOURCE_EXISTS, the Bicep parameter
# webAppExists). When it does, Bicep reads its current app settings and merges them, so the settings set by hand and
# by the workflows survive a provision (4.2). Any error stops the provision: guessing "false" would replace the set.
set -euo pipefail

: "${AZURE_ENV_NAME:?run this through azd (azd provision)}"
rg="rg-$AZURE_ENV_NAME"
app="app-$AZURE_ENV_NAME"

exists=false
if [[ "$(az group exists --name "$rg")" == true ]]; then
  count="$(az webapp list --resource-group "$rg" --query "length([?name=='$app'])" -o tsv)"
  if [[ "$count" == 1 ]]; then
    exists=true
  fi
fi

azd env set SERVICE_API_RESOURCE_EXISTS "$exists"
echo "Web app $app exists: $exists"
