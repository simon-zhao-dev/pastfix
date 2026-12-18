// The free Azure resources for the public demo (plan 3.1): one resource group, so `azd down` removes everything
// it holds. Not removed by `azd down`: the custom role definition from modules/deploy-identity.bicep (role definitions
// live at the subscription; free; `az role definition delete`). Not described here, and not removed either: the Neon
// project, the Entra app registrations, the Turnstile widget, and the GitHub environments and secrets.
targetScope = 'subscription'

@minLength(1)
@maxLength(40)
@description('The azd environment name, e.g. pastfix-prod. Every resource name is <prefix>-<this>.')
param environmentName string

@description('The web app, plan and identity region: East US is nearest Neon aws-us-east-1, but a subscription may have no F1 quota there (a Free Trial had it only in West US 3), so pick one where F1 validates.')
param location string

@allowed([
  'westus2'
  'centralus'
  'eastus2'
  'westeurope'
  'eastasia'
])
@description('The Static Web App region: one of its five allowed regions (it serves from a global network anyway).')
param swaLocation string = 'eastus2'

@description('Where the budget sends its two notifications.')
param alertEmail string

@description('The Entra tenant for the admin API; empty turns the admin API off.')
param adminTenantId string = ''

@description('The "PastFix API" app registration client ID (the token audience).')
param adminApiClientId string = ''

@description('The object ID of the one user who may use the admin API.')
param adminObjectId string = ''

@description('True once the web app exists, so its current app settings are read and merged instead of replaced. Required, with no default: infra/scripts/preprovision.sh sets it, and an unset value stops the run.')
param webAppExists bool

@description('The start of the OIDC subject GitHub signs this repository\'s workflows with, before ":environment:<name>": the sub_claim_prefix that `gh api repos/<owner>/<repo>/actions/oidc/customization/sub` prints, such as "repo:owner@123/repo@456" with immutable subjects, or "repo:owner/repo" for a repository without them. Its production and database environments may sign in as the deploy identity.')
param gitHubSubjectPrefix string

@description('The first day of the budget period (the first of the current month on the first provision).')
param budgetStartDate string = '${utcNow('yyyy-MM')}-01'

var tags = { 'azd-env-name': environmentName }

resource rg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-${environmentName}'
  location: location
  tags: tags
}

module resources 'resources.bicep' = {
  name: 'resources'
  scope: rg
  params: {
    environmentName: environmentName
    location: location
    swaLocation: swaLocation
    tags: tags
    alertEmail: alertEmail
    adminTenantId: adminTenantId
    adminApiClientId: adminApiClientId
    adminObjectId: adminObjectId
    webAppExists: webAppExists
    gitHubSubjectPrefix: gitHubSubjectPrefix
    budgetStartDate: budgetStartDate
  }
}

output AZURE_LOCATION string = location
output AZURE_RESOURCE_GROUP string = rg.name
output WEB_APP_NAME string = resources.outputs.webAppName
output STATIC_WEB_APP_NAME string = resources.outputs.staticWebAppName
output API_BASE_URL string = resources.outputs.apiBaseUrl
output SWA_HOSTNAME string = resources.outputs.staticWebAppHostname
output AZURE_DEPLOY_CLIENT_ID string = resources.outputs.deployClientId
