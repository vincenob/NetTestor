#!/usr/bin/env bash
# Deploys TakeSplitter hosted mode to Azure Container Apps, with an Azure Files share mounted at /data
# for footage, proxies and job history. Builds the image in the cloud, so no local Docker is needed.
#
# Usage:
#   IMAGE=ghcr.io/<owner>/nettestor:latest ./deploy/azure/deploy.sh [resource-group] [location] [app-name]
#   AZ_CLIENT_ID=<app id> AZ_CLIENT_SECRET=<secret> IMAGE=... ./deploy/azure/deploy.sh [resource-group] [location] [app-name]
# Without IMAGE the source is built in Azure (needs the source upload hosts reachable).
#
# Run it once without AZ_CLIENT_ID to get the hostname for the app registration's redirect URI, create the
# registration (see docs/azure.md), then run it again with the two variables set.
set -euo pipefail
RG="${1:-takesplitter-rg}"
LOCATION="${2:-westeurope}"
APP="${3:-takesplitter}"
ENV_NAME="${APP}-env"
STORAGE="${STORAGE:-$(echo "${APP}data$RANDOM" | tr -cd 'a-z0-9' | cut -c1-24)}"
SHARE="data"
TENANT="${AZ_TENANT_ID:-common}"

cd "$(dirname "$0")/../.."
echo "Resource group $RG in $LOCATION, app $APP"
az group create -n "$RG" -l "$LOCATION" -o none
az extension add --name containerapp --upgrade -y -o none 2>/dev/null || true
az provider register -n Microsoft.App --wait -o none
az provider register -n Microsoft.OperationalInsights --wait -o none

if ! az containerapp env show -n "$ENV_NAME" -g "$RG" -o none 2>/dev/null; then
  az containerapp env create -n "$ENV_NAME" -g "$RG" -l "$LOCATION" -o none
fi

# Persistent storage: an Azure Files share mounted into the container at /data.
EXISTING=$(az storage account list -g "$RG" --query "[?starts_with(name,'${APP}data')].name | [0]" -o tsv)
STORAGE="${EXISTING:-$STORAGE}"
if ! az storage account show -n "$STORAGE" -g "$RG" -o none 2>/dev/null; then
  az storage account create -n "$STORAGE" -g "$RG" -l "$LOCATION" --sku Standard_LRS --kind StorageV2 -o none
fi
KEY=$(az storage account keys list -n "$STORAGE" -g "$RG" --query '[0].value' -o tsv)
az storage share-rm create --storage-account "$STORAGE" -g "$RG" -n "$SHARE" --quota 512 -o none 2>/dev/null || true
az containerapp env storage set -n "$ENV_NAME" -g "$RG" --storage-name data --azure-file-account-name "$STORAGE" \
  --azure-file-account-key "$KEY" --azure-file-share-name "$SHARE" --access-mode ReadWrite -o none

# Create/update the app. With IMAGE set (e.g. ghcr.io/<owner>/nettestor:latest, built by the GitHub
# Actions workflow) the image is pulled from there; otherwise the source is built in the cloud.
if [ -n "${IMAGE:-}" ]; then
  if az containerapp show -n "$APP" -g "$RG" -o none 2>/dev/null; then
    az containerapp update -n "$APP" -g "$RG" --image "$IMAGE" -o none
  else
    az containerapp create -n "$APP" -g "$RG" --environment "$ENV_NAME" --image "$IMAGE" --ingress external --target-port 8080 \
      --cpu 2.0 --memory 4Gi --min-replicas 1 --max-replicas 1 \
      --env-vars "AzureAd__TenantId=$TENANT" "TakeSplitter__DataDir=/data" -o none
  fi
else
  az containerapp up -n "$APP" -g "$RG" --environment "$ENV_NAME" --source . --ingress external --target-port 8080 \
    --env-vars "AzureAd__TenantId=$TENANT" "TakeSplitter__DataDir=/data" -o none
fi

FQDN=$(az containerapp show -n "$APP" -g "$RG" --query properties.configuration.ingress.fqdn -o tsv)

if [ -n "${AZ_CLIENT_ID:-}" ]; then
  az containerapp secret set -n "$APP" -g "$RG" --secrets "azuread-client-secret=${AZ_CLIENT_SECRET:?AZ_CLIENT_SECRET is required with AZ_CLIENT_ID}" -o none
  az containerapp update -n "$APP" -g "$RG" --set-env-vars "AzureAd__ClientId=$AZ_CLIENT_ID" "AzureAd__ClientSecret=secretref:azuread-client-secret" "AzureAd__TenantId=$TENANT" -o none
fi

# Resources, the volume mount, and one always-on replica so background jobs are not scaled away mid-run.
TMP=$(mktemp)
az containerapp show -n "$APP" -g "$RG" -o yaml > "$TMP"
python3 - "$TMP" <<'PY'
import sys, yaml
p = sys.argv[1]; d = yaml.safe_load(open(p))
t = d['properties']['template']
t['scale'] = {'minReplicas': 1, 'maxReplicas': 1}
t['volumes'] = [{'name': 'data', 'storageName': 'data', 'storageType': 'AzureFile'}]
for c in t['containers']:
    c['resources'] = {'cpu': 2.0, 'memory': '4Gi'}
    c['volumeMounts'] = [{'volumeName': 'data', 'mountPath': '/data'}]
yaml.safe_dump(d, open(p, 'w'))
PY
az containerapp update -n "$APP" -g "$RG" --yaml "$TMP" -o none
rm -f "$TMP"

echo
echo "Deployed: https://$FQDN"
echo "Redirect URI for the app registration: https://$FQDN/signin-oidc"
[ -z "${AZ_CLIENT_ID:-}" ] && echo "Sign-in is not configured yet: create the app registration, then rerun with AZ_CLIENT_ID and AZ_CLIENT_SECRET."
exit 0
