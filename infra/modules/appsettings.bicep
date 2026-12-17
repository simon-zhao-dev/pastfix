// Writes the web app's settings (4.2). A separate deployment, because ARM refuses to read a resource's current
// settings (list) in the same template that writes them (a circular dependency). The parent reads them and passes
// the merged set here; @secure() keeps the values (the OpenRouter key, the connection string) out of the
// deployment history.
param webAppName string

@secure()
param settings object

resource webApp 'Microsoft.Web/sites@2024-04-01' existing = {
  name: webAppName
}

resource appSettings 'Microsoft.Web/sites/config@2024-04-01' = {
  parent: webApp
  name: 'appsettings'
  properties: settings
}
