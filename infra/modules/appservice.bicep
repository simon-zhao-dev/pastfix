// App Service F1 (Free, Linux, one shared instance) and the API's web app (plan 3.1, 4.2).
param planName string
param webAppName string
param location string
param tags object
param staticWebAppHostname string
param adminTenantId string
param adminApiClientId string
param adminObjectId string

@description('True once the web app exists: its current app settings are read and merged. False on the first provision, when there is nothing to read.')
param webAppExists bool

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: planName
  location: location
  tags: tags
  kind: 'linux'
  sku: {
    name: 'F1'
    tier: 'Free'
    capacity: 1
  }
  properties: {
    reserved: true
  }
}

resource webApp 'Microsoft.Web/sites@2024-04-01' = {
  name: webAppName
  location: location
  tags: union(tags, { 'azd-service-name': 'api' })
  kind: 'app,linux'
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      alwaysOn: false // Not available on Free: the app unloads after 20 idle minutes.
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      scmMinTlsVersion: '1.2'
      http20Enabled: true
      healthCheckPath: '/api/health' // On Free it only reports; it never replaces the instance.
    }
  }
}

// Publishing with basic auth (FTP and SCM user/password) is turned off: deploys use OIDC and Entra tokens (5.1).
resource ftpBasicAuth 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: webApp
  name: 'ftp'
  properties: {
    allow: false
  }
}

resource scmBasicAuth 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: webApp
  name: 'scm'
  properties: {
    allow: false
  }
}

// Application logging to the file system at Information: container stdout lands in /home/LogFiles, and
// `az webapp log tail` streams it. On Linux the quota and retention live in the file-system HTTP log settings.
// No Log Analytics, no Application Insights, no diagnostic settings.
resource logs 'Microsoft.Web/sites/config@2024-04-01' = {
  parent: webApp
  name: 'logs'
  properties: {
    applicationLogs: {
      fileSystem: {
        level: 'Information'
      }
    }
    httpLogs: {
      fileSystem: {
        enabled: true
        retentionInMb: 25
        retentionInDays: 3
      }
    }
  }
}

// The settings this template owns (4.2). The section 6 limits match src/PastFix.Api/appsettings.json.
var bicepOwnedSettings = {
  ASPNETCORE_ENVIRONMENT: 'Production'
  Search__Mode: 'keyword'
  Cors__Origins__0: 'https://${staticWebAppHostname}'
  Proxy__TrustForwardedHeaders: 'true'
  State__Path: '/home/pastfix'
  Database__Pooler: 'true'
  Limits__AnswersPerHour: '10'
  Limits__ConcurrentAnswers: '4'
  Limits__HybridPerHour: '60'
  Limits__RequestsPerMinute: '60'
  Limits__RequestsPerHour: '600'
  Limits__CpuSecondsPerDay: '3600'
  Limits__BytesOutPerDay: '165000000'
  Admin__TenantId: adminTenantId
  Admin__ApiClientId: adminApiClientId
  Admin__ObjectId: adminObjectId
  Turnstile__Enabled: 'true'
  Turnstile__Hostname: staticWebAppHostname
  WEBSITE_RUN_FROM_PACKAGE: '1'
  WEBSITE_HTTPLOGGING_RETENTION_DAYS: '3' // what the logs config sets; kept so the two agree
}

// `sites/config 'appsettings'` replaces the whole set. The settings set by hand (OpenRouter__ApiKey,
// ConnectionStrings__PastFix, Turnstile__SecretKey) and by the workflows (PASTFIX_LOAD_ID, PASTFIX_SCHEMA_VERSION,
// PASTFIX_DEPLOYED_SHA) are never written here, so the current settings are read and kept: union(current, owned).
// Written after the logs config: turning on HTTP logs rewrites the app settings (it adds
// WEBSITE_HTTPLOGGING_RETENTION_DAYS), and run in parallel it replaced this set on the first provision.
// A key removed from bicepOwnedSettings stays on the app (union keeps it from the current set): remove it by hand.
module appSettings 'appsettings.bicep' = {
  name: '${webAppName}-appsettings'
  params: {
    webAppName: webApp.name
    settings: union(webAppExists ? list('${webApp.id}/config/appsettings', '2024-04-01').properties : {}, bicepOwnedSettings)
  }
  dependsOn: [
    logs
  ]
}

output webAppName string = webApp.name
output defaultHostname string = webApp.properties.defaultHostName
