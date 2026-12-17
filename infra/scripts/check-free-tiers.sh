#!/usr/bin/env bash
# "Everything is free", checked (plan 4.5): lists every resource in the resource group with its SKU and fails on
# anything not in the allow-list. Then prints the month-to-date cost, which should be 0.00 (it can be a day late).
#
# Usage: check-free-tiers.sh <resource group>     (needs `az login`; reads only)
set -euo pipefail

rg="${1:-}"
if [[ -z "$rg" ]]; then
  echo "usage: check-free-tiers.sh <resource group>" >&2
  exit 2
fi

lower() { tr '[:upper:]' '[:lower:]'; }

# The F1 plans in the group: a web app is free only on one of these.
free_plans=""
not_free=0
printf '%-40s %-50s %-8s %-8s %s\n' NAME TYPE SKU TIER VERDICT

rows="$(az resource list -g "$rg" --query "[].[name, type, id]" -o tsv)"

# Plans and static web apps first, so the web apps can be checked against the free plans.
while IFS=$'\t' read -r name type id; do
  [[ -n "$name" ]] || continue
  case "$(lower <<< "$type")" in
    microsoft.web/serverfarms)
      read -r sku tier < <(az appservice plan show --ids "$id" --query "join(' ', [sku.name, sku.tier])" -o tsv)
      if [[ "$sku" == "F1" && "$tier" == "Free" ]]; then
        verdict=FREE
        free_plans="$free_plans $(lower <<< "$id")"
      else
        verdict="NOT FREE"
      fi
      ;;
    microsoft.web/staticsites)
      read -r sku tier < <(az staticwebapp show --name "$name" --resource-group "$rg" --query "join(' ', [sku.name, sku.tier])" -o tsv)
      if [[ "$sku" == "Free" ]]; then verdict=FREE; else verdict="NOT FREE"; fi
      ;;
    *) continue ;;
  esac
  [[ "$verdict" == FREE ]] || not_free=1
  printf '%-40s %-50s %-8s %-8s %s\n' "$name" "$type" "$sku" "$tier" "$verdict"
done <<< "$rows"

while IFS=$'\t' read -r name type id; do
  [[ -n "$name" ]] || continue
  sku="-"
  tier="-"
  case "$(lower <<< "$type")" in
    microsoft.web/serverfarms | microsoft.web/staticsites) continue ;;
    microsoft.web/sites)
      plan="$(az webapp show --ids "$id" --query appServicePlanId -o tsv | lower)"
      if [[ " $free_plans " == *" $plan "* ]]; then verdict=FREE; else verdict="NOT FREE"; fi
      tier="(plan ${plan##*/})"
      ;;
    microsoft.managedidentity/userassignedidentities)
      verdict=FREE # No SKU and no charge.
      ;;
    *)
      verdict="NOT FREE" # Not in the allow-list.
      ;;
  esac
  [[ "$verdict" == FREE ]] || not_free=1
  printf '%-40s %-50s %-8s %-8s %s\n' "$name" "$type" "$sku" "$tier" "$verdict"
done <<< "$rows"

# The month-to-date cost from the Cost Management Query API. Informational: it can be a day or more late.
subscription="$(az account show --query id -o tsv)"
query='{"type":"ActualCost","timeframe":"MonthToDate","dataset":{"granularity":"None","aggregation":{"totalCost":{"name":"Cost","function":"Sum"}}}}'
if cost="$(az rest --method post \
  --url "https://management.azure.com/subscriptions/$subscription/resourceGroups/$rg/providers/Microsoft.CostManagement/query?api-version=2023-11-01" \
  --body "$query" --query "properties.rows[0][0]" -o tsv 2> /dev/null)"; then
  printf 'Month-to-date cost of %s: %.2f (can be a day or more late)\n' "$rg" "${cost:-0}"
else
  echo "Month-to-date cost of $rg: unavailable (the Cost Management query failed)" >&2
fi

if ((not_free)); then
  echo "NOT FREE: at least one resource above is not in the free allow-list." >&2
  exit 1
fi
echo "All resources in $rg are free."
