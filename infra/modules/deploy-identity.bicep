// The identity GitHub Actions signs in as (OIDC, no secret), for the production and database environments only.
// Its roles are on the web app and the static web app, never on the resource group: it can deploy, set app settings
// and restart, but not create resources, change the plan's SKU or assign roles.
param name string
param location string
param tags object
param gitHubRepository string
param webAppName string
param staticWebAppName string

// Built-in role definition IDs.
var websiteContributor = 'de139f84-1756-47ae-9be6-808fbbe84772'
var contributor = 'b24988ac-6180-42a0-ab88-20f7382dd24c'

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
    subject: 'repo:${gitHubRepository}:environment:production'
    audiences: ['api://AzureADTokenExchange']
  }
}

resource database 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: identity
  name: 'github-database'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: 'repo:${gitHubRepository}:environment:database'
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

resource staticWebAppRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(staticWebApp.id, identity.id, contributor)
  scope: staticWebApp
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', contributor)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

output clientId string = identity.properties.clientId
