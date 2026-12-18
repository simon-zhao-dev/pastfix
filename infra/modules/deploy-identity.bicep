// The identity GitHub Actions signs in as (OIDC, no secret), for the production and database environments only.
// Its write roles are on the web app (Website Contributor) and the static web app (a custom role that can only read it
// and get its deployment token), plus Reader on the resource group so check-free-tiers.sh can list every resource
// and its cost. It can deploy, set app settings and restart, but not create resources, change a SKU or assign roles.
param name string
param location string
param tags object
@description('The repository\'s OIDC subject prefix (see main.bicep), such as "repo:owner@123/repo@456".')
param gitHubSubjectPrefix string
param webAppName string
param staticWebAppName string

// Built-in role definition IDs.
var websiteContributor = 'de139f84-1756-47ae-9be6-808fbbe84772'
var reader = 'acdd72a7-3385-48ef-bd42-f606fba81ae7'

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: name
  location: location
  tags: tags
}

// One at a time: concurrent writes of federated credentials on one identity are rejected.
resource production 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: identity
  name: 'github-production'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: '${gitHubSubjectPrefix}:environment:production'
    audiences: ['api://AzureADTokenExchange']
  }
}

resource database 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: identity
  name: 'github-database'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: '${gitHubSubjectPrefix}:environment:database'
    audiences: ['api://AzureADTokenExchange']
  }
  dependsOn: [production]
}

resource webApp 'Microsoft.Web/sites@2024-04-01' existing = {
  name: webAppName
}

resource staticWebApp 'Microsoft.Web/staticSites@2024-04-01' existing = {
  name: staticWebAppName
}

resource webAppRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(webApp.id, identity.id, websiteContributor)
  scope: webApp
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', websiteContributor)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// Only what the deploy job needs on the static web app: read it and list its deployment token. Contributor would
// also let a compromised workflow change its SKU. Custom role definitions are free.
resource staticWebAppDeployer 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, 'pastfix-static-web-app-deployer')
  properties: {
    roleName: 'PastFix static web app deployer (${resourceGroup().name})'
    description: 'Reads the static web apps in this resource group and lists their deployment tokens. Nothing else.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: [
          'Microsoft.Web/staticSites/read'
          'Microsoft.Web/staticSites/listSecrets/action'
        ]
        notActions: []
      }
    ]
  }
}

resource staticWebAppRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(staticWebApp.id, identity.id, staticWebAppDeployer.id)
  scope: staticWebApp
  properties: {
    roleDefinitionId: staticWebAppDeployer.id
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource resourceGroupReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, identity.id, reader)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', reader)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

output clientId string = identity.properties.clientId
