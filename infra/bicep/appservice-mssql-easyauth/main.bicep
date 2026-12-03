/*
================================================================================
Scenario 1: Azure App Service (Linux Container) + Azure SQL + Azure Easy Auth
================================================================================
What this template deploys:
  1. Azure SQL Server + Azure SQL Database (Basic 5 DTU by default) + firewall
     rule allowing Azure-hosted services (including this App Service).
  2. Azure App Service Plan (Linux B1 by default) + Web App running the MapDoc
     container image (`ghcr.io/johnstrand/json-map-documenter:latest`) on port 8080.
  3. Azure App Service Easy Auth v2 (`authsettingsV2`) backed by Microsoft Entra ID,
     so Azure terminates authentication at the platform edge and injects
     `X-MS-CLIENT-PRINCIPAL*` headers into MapDoc (`Auth__Provider=EasyAuth`).

Prerequisites before deploying:
  1. Register an App Registration in Microsoft Entra ID:
       Azure Portal -> Microsoft Entra ID -> App registrations -> + New registration
       - Name: "MapDoc" (or similar)
       - Supported account types: "Accounts in this organizational directory only"
       - Redirect URI (Web): you can leave blank now and add the `easyAuthCallbackUrl`
         output printed by this deployment afterwards:
         `https://<webAppName>.azurewebsites.net/.auth/login/aad/callback`
  2. Copy:
       - Application (client) ID -> `entraClientId`
       - Directory (tenant) ID -> `entraTenantId`
  3. Create a Client Secret:
       App registration -> Certificates & secrets -> + New client secret -> copy the **Value**
       (NOT the Secret ID!) -> `entraClientSecret`.

Deploy command (PowerShell / Bash):
  az group create --name rg-mapdoc-easyauth --location westeurope
  az deployment group create \
    --resource-group rg-mapdoc-easyauth \
    --template-file infra/bicep/appservice-mssql-easyauth/main.bicep \
    --parameters infra/bicep/appservice-mssql-easyauth/main.bicepparam \
    --parameters sqlAdminPassword='<STRONG_SQL_PASSWORD>' entraClientSecret='<ENTRA_CLIENT_SECRET_VALUE>'

Post-deployment steps:
  1. Copy the `easyAuthCallbackUrl` deployment output and add it under:
     Entra ID -> App registrations -> <your app> -> Authentication -> Web -> Redirect URIs.
  2. Also enable "ID tokens" under Implicit grant and hybrid flows (required by App Service Easy Auth v2).
  3. Open `appUrl` in your browser!
================================================================================
*/

targetScope = 'resourceGroup'

@description('Azure region for all resources (e.g., "westeurope", "eastus", "swedencentral").')
param location string = resourceGroup().location

@description('Globally unique name for the Azure App Service (becomes https://<webAppName>.azurewebsites.net). Only lowercase letters, numbers, and hyphens.')
param webAppName string

@description('Name of the App Service Plan.')
param appServicePlanName string = '${webAppName}-plan'

@description('App Service Plan SKU name. "B1" (Basic) is recommended for small teams; use "P1v3" or higher for production SLA.')
@allowed([
  'B1'
  'B2'
  'S1'
  'P1v3'
  'P2v3'
])
param appServiceSkuName string = 'B1'

@description('Container image to deploy from GHCR (or your own ACR). Defaults to the public multi-arch MapDoc image.')
param containerImage string = 'ghcr.io/johnstrand/json-map-documenter:latest'

@description('Globally unique name for the Azure SQL logical server (becomes <sqlServerName>.database.windows.net). Lowercase letters, numbers, and hyphens only.')
param sqlServerName string = '${webAppName}-sql'

@description('Name of the Azure SQL Database that MapDoc will auto-migrate on startup.')
param sqlDatabaseName string = 'MapDocDb'

@description('Azure SQL Database SKU name. "Basic" (5 DTU, ~5 USD/mo) works well for documentation catalogs; use "S0"/"S1" or GP_S_Gen5_1 for heavier use.')
param sqlDatabaseSkuName string = 'Basic'

@description('SQL Server administrator login username (must not be "sa", "admin", or "administrator").')
param sqlAdminLogin string = 'mapdocadmin'

@secure()
@description('SQL Server administrator password (min 8 chars, must include upper, lower, digit/symbol). Pass via CLI --parameters sqlAdminPassword=... instead of committing to Git.')
param sqlAdminPassword string

@description('''
Microsoft Entra ID Directory (tenant) ID GUID.
Where to find it: Azure Portal -> Microsoft Entra ID -> Overview -> "Tenant ID".
Format: GUID, e.g., "11111111-2222-3333-4444-555555555555".
''')
param entraTenantId string

@description('''
Application (client) ID GUID of the Entra ID App Registration created for App Service Easy Auth.
Where to find it: Azure Portal -> Microsoft Entra ID -> App registrations -> <Your App> -> Overview -> "Application (client) ID".
Format: GUID, e.g., "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee".
''')
param entraClientId string

@secure()
@description('''
Client secret VALUE (not the Secret ID!) for the Entra ID App Registration.
Where to find it: Entra ID -> App registrations -> <Your App> -> Certificates & secrets -> New client secret -> copy the "Value" column immediately.
Stored in App Service setting MICROSOFT_PROVIDER_AUTHENTICATION_SECRET. Pass via CLI --parameters entraClientSecret=...
''')
param entraClientSecret string

@description('''
Controls MapDoc user authorization after Entra ID / Easy Auth signs the user in:
- false (recommended): Only users pre-added to the Users table (or InitialAdminEmail) can use MapDoc.
- true: Any user who successfully authenticates against your Entra ID tenant is auto-provisioned as a standard User.
''')
param allowAnyAuthenticatedUser bool = false

@description('''
Allows authenticated users who are not yet in the Users table to submit a self-service access request (requires allowAnyAuthenticatedUser = false):
- false (default): Unknown authenticated users see "Access Not Authorized" and must be pre-added by an Admin.
- true: Unknown authenticated users can click "Request Access" (with an optional note); Admins can Grant or Deny in /users -> Grants & Denied Grants.
''')
param allowAuthenticatedUserAccessRequest bool = false

@description('''
Optional comma-separated email address(es) seeded as enabled Admin users on startup (e.g., "alice@contoso.com").
If left empty, the first signed-in user will see a one-time "Claim Initial Admin" screen on `/setup`.
''')
param initialAdminEmail string = ''

@description('Set true only if you want the sample OrderToCash showcase data seeded on an empty database.')
param seedDemoData bool = false

var sqlConnectionString = 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Initial Catalog=${sqlDatabaseName};User ID=${sqlAdminLogin};Password=${sqlAdminPassword};Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;'

resource sqlServer 'Microsoft.Sql/servers@2023-08-01-preview' = {
  name: sqlServerName
  location: location
  properties: {
    administratorLogin: sqlAdminLogin
    administratorLoginPassword: sqlAdminPassword
    version: '12.0'
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
  }
}

// Allow Azure services (including App Service outbound IPs) to connect to Azure SQL
resource sqlAllowAzureServices 'Microsoft.Sql/servers/firewallRules@2023-08-01-preview' = {
  parent: sqlServer
  name: 'AllowAllWindowsAzureIps'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

resource sqlDatabase 'Microsoft.Sql/servers/databases@2023-08-01-preview' = {
  parent: sqlServer
  name: sqlDatabaseName
  location: location
  sku: {
    name: sqlDatabaseSkuName
  }
}

resource appServicePlan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: appServicePlanName
  location: location
  kind: 'linux'
  sku: {
    name: appServiceSkuName
  }
  properties: {
    reserved: true // Required for Linux plans
  }
}

resource webApp 'Microsoft.Web/sites@2023-12-01' = {
  name: webAppName
  location: location
  kind: 'app,linux,container'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: appServicePlan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOCKER|${containerImage}'
      alwaysOn: true
      webSocketsEnabled: true // Required for Blazor Interactive Server SignalR circuits
      healthCheckPath: '/health'
      appSettings: [
        {
          // Tells App Service which port the MapDoc container listens on (Dockerfile sets ASPNETCORE_HTTP_PORTS=8080)
          name: 'WEBSITES_PORT'
          value: '8080'
        }
        {
          name: 'Database__Provider'
          value: 'SqlServer'
        }
        {
          name: 'ConnectionStrings__DefaultConnection'
          value: sqlConnectionString
        }
        {
          name: 'Database__AutoMigrate'
          value: 'true'
        }
        {
          name: 'Database__SeedDemoData'
          value: string(seedDemoData)
        }
        {
          name: 'Auth__Provider'
          value: 'EasyAuth'
        }
        {
          name: 'Auth__AllowAnyAuthenticatedUser'
          value: string(allowAnyAuthenticatedUser)
        }
        {
          name: 'Auth__AllowAuthenticatedUserAccessRequest'
          value: string(allowAuthenticatedUserAccessRequest)
        }
        {
          name: 'Auth__InitialAdminEmail'
          value: initialAdminEmail
        }
        {
          // Optional Easy Auth login redirect when direct unauthenticated requests reach the app
          name: 'Auth__EasyAuth__LoginPath'
          value: '/.auth/login/aad'
        }
        {
          name: 'Auth__EasyAuth__LogoutPath'
          value: '/.auth/logout'
        }
        {
          // Referenced by authsettingsV2 below via clientSecretSettingName
          name: 'MICROSOFT_PROVIDER_AUTHENTICATION_SECRET'
          value: entraClientSecret
        }
      ]
    }
  }
  dependsOn: [
    sqlDatabase
  ]
}

// Configure Azure App Service Easy Auth v2 with Microsoft Entra ID
resource easyAuth 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: webApp
  name: 'authsettingsV2'
  properties: {
    platform: {
      enabled: true
      runtimeVersion: '~1'
    }
    globalValidation: {
      requireAuthentication: true
      unauthenticatedClientAction: 'RedirectToLoginPage'
      redirectToProvider: 'azureactivedirectory'
      excludedPaths: [
        '/health'
      ]
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          openIdIssuer: '${environment().authentication.loginEndpoint}${entraTenantId}/v2.0'
          clientId: entraClientId
          clientSecretSettingName: 'MICROSOFT_PROVIDER_AUTHENTICATION_SECRET'
        }
        validation: {
          allowedAudiences: [
            'api://${entraClientId}'
            entraClientId
          ]
        }
      }
    }
    login: {
      tokenStore: {
        enabled: true
      }
    }
  }
}

@description('Public HTTPS URL of your MapDoc App Service.')
output appUrl string = 'https://${webApp.properties.defaultHostName}'

@description('Health probe URL exposed by MapDoc (excluded from Easy Auth so App Service health checks succeed).')
output healthCheckUrl string = 'https://${webApp.properties.defaultHostName}/health'

@description('Add THIS exact URL as a Web Redirect URI in your Entra ID App Registration (Authentication -> Platform configurations -> Web).')
output easyAuthCallbackUrl string = 'https://${webApp.properties.defaultHostName}/.auth/login/aad/callback'

@description('Fully qualified domain name of the provisioned Azure SQL Server.')
output sqlServerFqdn string = sqlServer.properties.fullyQualifiedDomainName
