// Static Web Apps, Free: 100 GB a month and no overage (the site stops being served instead).
param name string
param location string
param tags object

resource staticWebApp 'Microsoft.Web/staticSites@2024-04-01' = {
  name: name
  location: location
  tags: union(tags, { 'azd-service-name': 'web' })
  sku: {
    name: 'Free'
    tier: 'Free'
  }
  properties: {
    // Deployed with a token by azd or the deploy job, not linked to a repository.
    provider: 'Custom'
  }
}

output name string = staticWebApp.name
output defaultHostname string = staticWebApp.properties.defaultHostname
