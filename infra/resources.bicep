// Everything in the resource group: the static web app first (the API's CORS origin and Turnstile hostname are its
// default hostname), then the web app, the deploy identity with its two scoped roles, and the budget.
param environmentName string
param location string
param swaLocation string
param tags object
param alertEmail string
param adminTenantId string
param adminApiClientId string
param adminObjectId string
param webAppExists bool
param gitHubRepository string
param budgetStartDate string

module staticWebApp 'modules/staticwebapp.bicep' = {
  name: 'staticwebapp'
  params: {
    name: 'swa-${environmentName}'
    location: swaLocation
    tags: tags
  }
}

module appService 'modules/appservice.bicep' = {
  name: 'appservice'
  params: {
    planName: 'asp-${environmentName}'
    webAppName: 'app-${environmentName}'
    location: location
    tags: tags
    staticWebAppHostname: staticWebApp.outputs.defaultHostname
    adminTenantId: adminTenantId
    adminApiClientId: adminApiClientId
    adminObjectId: adminObjectId
    webAppExists: webAppExists
  }
}

module deployIdentity 'modules/deploy-identity.bicep' = {
  name: 'deploy-identity'
  params: {
    name: 'id-${environmentName}-deploy'
    location: location
    tags: tags
    gitHubRepository: gitHubRepository
    webAppName: appService.outputs.webAppName
    staticWebAppName: staticWebApp.outputs.name
  }
}

module budget 'modules/budget.bicep' = {
  name: 'budget'
  params: {
    name: 'budget-${environmentName}'
    alertEmail: alertEmail
    startDate: budgetStartDate
  }
}

output webAppName string = appService.outputs.webAppName
output apiBaseUrl string = 'https://${appService.outputs.defaultHostname}'
output staticWebAppName string = staticWebApp.outputs.name
output staticWebAppHostname string = staticWebApp.outputs.defaultHostname
output deployClientId string = deployIdentity.outputs.clientId
