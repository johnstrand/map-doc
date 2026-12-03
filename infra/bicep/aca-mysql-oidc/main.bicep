/*
================================================================================
Scenario 3: Azure Container Apps + Azure Database for MySQL + Generic OIDC
================================================================================
What this template deploys:
  1. Log Analytics Workspace + Azure Container Apps Managed Environment.
  2. Azure Database for MySQL Flexible Server (MySQL 8.4, Standard_B1ms) with a
     `mapdoc` database and Azure services firewall rule.
  3. Azure Container App running `ghcr.io/johnstrand/json-map-documenter:latest`
     with EF Core MySQL (`Database__Provider=MySql`) and any standard OpenID
     Connect identity provider (`Auth__Provider=Oidc`, PKCE authorization code).

Prerequisites before deploying:
  1. In your OIDC provider (Keycloak, Auth0, Okta, Authentik, Google, etc.),
     create an OIDC Web / Confidential Client application.
  2. Determine your **OIDC Authority URL** (`oidcAuthority`):
     This is the base Issuer URL BEFORE `/.well-known/openid-configuration`.
     You can verify it by opening `<oidcAuthority>/.well-known/openid-configuration`
     in your browser and checking that JSON metadata is returned!
     Examples by provider:
       - Keycloak:  https://keycloak.example.com/realms/my-realm
       - Auth0:     https://my-tenant.us.auth0.com
       - Okta:      https://my-org.okta.com/oauth2/default
       - Authentik: https://auth.example.com/application/o/mapdoc/
       - Google:    https://accounts.google.com
  3. Copy the Client ID (`oidcClientId`) and Client Secret (`oidcClientSecret`).

Deploy command:
  az group create --name rg-mapdoc-aca-mysql --location westeurope
  az deployment group create \
    --resource-group rg-mapdoc-aca-mysql \
    --template-file infra/bicep/aca-mysql-oidc/main.bicep \
    --parameters infra/bicep/aca-mysql-oidc/main.bicepparam \
    --parameters mysqlAdminPassword='<STRONG_MYSQL_PASSWORD>' oidcClientSecret='<OIDC_CLIENT_SECRET>'

Post-deployment steps:
  1. Register the `oidcCallbackUrl` output (`https://<fqdn>/signin-oidc`) as an
     Allowed Callback / Redirect URI in your OIDC provider.
  2. Register `oidcPostLogoutRedirectUrl` (`https://<fqdn>/signout-callback-oidc`)
     as an Allowed Post-Logout Redirect URI in your OIDC provider.
  3. Open `appUrl` in your browser!
================================================================================
*/

targetScope = 'resourceGroup'

@description('Azure region for all resources (e.g., "westeurope", "eastus", "swedencentral").')
param location string = resourceGroup().location

@description('Base prefix used to name the Log Analytics workspace, Container Apps environment, and Container App.')
param appName string = 'mapdoc'

@description('Container image to deploy from GHCR (or ACR).')
param containerImage string = 'ghcr.io/johnstrand/json-map-documenter:latest'

@description('Globally unique MySQL Flexible Server name (becomes <mysqlServerName>.mysql.database.azure.com). Lowercase letters, numbers, and hyphens only.')
param mysqlServerName string = '${appName}-mysql-${uniqueString(resourceGroup().id)}'

@description('MySQL database name created for MapDoc.')
param mysqlDatabaseName string = 'mapdoc'

@description('MySQL administrator username.')
param mysqlAdminLogin string = 'mapdocadmin'

@secure()
@description('MySQL administrator password. Pass via CLI --parameters mysqlAdminPassword=... instead of committing to Git.')
param mysqlAdminPassword string

@description('MySQL Flexible Server SKU. "Standard_B1ms" is cost-effective for small/medium teams.')
param mysqlSkuName string = 'Standard_B1ms'

@description('''
OpenID Connect Issuer / Authority base URL (do NOT include `/.well-known/openid-configuration`).
Verify it by opening `<oidcAuthority>/.well-known/openid-configuration` in a browser.
Concrete examples:
- Keycloak:  "https://keycloak.example.com/realms/my-realm"
- Auth0:     "https://my-tenant.us.auth0.com"
- Okta:      "https://my-org.okta.com/oauth2/default"
- Authentik: "https://auth.example.com/application/o/mapdoc/"
- Google:    "https://accounts.google.com"
''')
param oidcAuthority string

@description('Client ID issued by your OIDC identity provider for the MapDoc application.')
param oidcClientId string

@secure()
@description('Client Secret issued by your OIDC provider (leave empty only if using a PKCE public client without a secret). Pass via CLI --parameters oidcClientSecret=...')
param oidcClientSecret string = ''

@description('Space-separated OIDC scopes requested during login. "openid profile email" works for almost all providers.')
param oidcScopes string = 'openid profile email'

@description('Optional custom claim name in the ID token/userinfo for user email if your IdP does not emit standard `email` or `preferred_username` (e.g., "mail").')
param oidcEmailClaimType string = ''

@description('Optional custom claim name for display name if your IdP does not emit `name` (e.g., "displayName").')
param oidcNameClaimType string = ''

@description('Optional custom claim name for stable user ID if your IdP does not emit `sub` or `oid`.')
param oidcSubjectClaimType string = ''

@description('''
Controls MapDoc user authorization after OIDC login:
- false (recommended): Only users in the Users table (or InitialAdminEmail) can access MapDoc.
- true: Any user who authenticates with your OIDC provider is auto-provisioned as a standard User.
''')
param allowAnyAuthenticatedUser bool = false

@description('''
Allows authenticated users who are not yet in the Users table to submit a self-service access request (requires allowAnyAuthenticatedUser = false):
- false (default): Unknown authenticated users see "Access Not Authorized" and must be pre-added by an Admin.
- true: Unknown authenticated users can submit an access request; Admins review pending/denied requests in /users -> Grants & Denied Grants.
''')
param allowAuthenticatedUserAccessRequest bool = false

@description('''
Optional comma-separated email(s) seeded as enabled Admin users on startup (e.g., "alice@example.com").
Leave empty to let the first authenticated user claim Admin on the one-time /setup screen.
''')
param initialAdminEmail string = ''

@description('Set true only to seed the sample OrderToCash demo data on an empty database.')
param seedDemoData bool = false

var logAnalyticsName = '${appName}-logs-${uniqueString(resourceGroup().id)}'
var environmentName = '${appName}-env'
var mysqlConnectionString = 'Server=${mysqlServer.properties.fullyQualifiedDomainName};Port=3306;Database=${mysqlDatabaseName};Uid=${mysqlAdminLogin};Pwd=${mysqlAdminPassword};SslMode=Required;'
var hasOidcSecret = !empty(oidcClientSecret)

var containerSecrets = concat(
  [
    {
      name: 'db-connection-string'
      value: mysqlConnectionString
    }
  ],
  hasOidcSecret
    ? [
        {
          name: 'oidc-client-secret'
          value: oidcClientSecret
        }
      ]
    : []
)

var containerEnv = concat(
  [
    {
      name: 'Database__Provider'
      value: 'MySql'
    }
    {
      name: 'ConnectionStrings__DefaultConnection'
      secretRef: 'db-connection-string'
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
      value: 'Oidc'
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
      name: 'Auth__Oidc__Authority'
      value: oidcAuthority
    }
    {
      name: 'Auth__Oidc__ClientId'
      value: oidcClientId
    }
    {
      name: 'Auth__Oidc__Scopes'
      value: oidcScopes
    }
    {
      name: 'Auth__Oidc__EmailClaimType'
      value: oidcEmailClaimType
    }
    {
      name: 'Auth__Oidc__NameClaimType'
      value: oidcNameClaimType
    }
    {
      name: 'Auth__Oidc__SubjectClaimType'
      value: oidcSubjectClaimType
    }
  ],
  hasOidcSecret
    ? [
        {
          name: 'Auth__Oidc__ClientSecret'
          secretRef: 'oidc-client-secret'
        }
      ]
    : []
)

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logAnalyticsName
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
  }
}

resource containerAppEnv 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: environmentName
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
  }
}

resource mysqlServer 'Microsoft.DBforMySQL/flexibleServers@2023-12-30' = {
  name: mysqlServerName
  location: location
  sku: {
    name: mysqlSkuName
    tier: 'Burstable'
  }
  properties: {
    version: '8.4'
    administratorLogin: mysqlAdminLogin
    administratorLoginPassword: mysqlAdminPassword
    storage: {
      storageSizeGB: 20
      autoGrow: 'Enabled'
    }
    backup: {
      backupRetentionDays: 7
      geoRedundantBackup: 'Disabled'
    }
    highAvailability: {
      mode: 'Disabled'
    }
  }
}

resource mysqlAllowAzure 'Microsoft.DBforMySQL/flexibleServers/firewallRules@2023-12-30' = {
  parent: mysqlServer
  name: 'AllowAllAzureServices'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

resource mysqlDb 'Microsoft.DBforMySQL/flexibleServers/databases@2023-12-30' = {
  parent: mysqlServer
  name: mysqlDatabaseName
  properties: {
    charset: 'utf8mb4'
    collation: 'utf8mb4_unicode_ci'
  }
}

resource containerApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  properties: {
    managedEnvironmentId: containerAppEnv.id
    configuration: {
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      secrets: containerSecrets
    }
    template: {
      containers: [
        {
          name: 'mapdoc'
          image: containerImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: containerEnv
          probes: [
            {
              type: 'Liveness'
              httpGet: {
                path: '/health'
                port: 8080
              }
              initialDelaySeconds: 10
              periodSeconds: 30
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/health'
                port: 8080
              }
              initialDelaySeconds: 5
              periodSeconds: 10
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 2
      }
    }
  }
  dependsOn: [
    mysqlDb
    mysqlAllowAzure
  ]
}

@description('Public HTTPS URL of your MapDoc Container App.')
output appUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}'

@description('Health probe URL exposed by MapDoc.')
output healthCheckUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}/health'

@description('Add THIS exact URL as an Allowed Callback / Redirect URI in your OIDC provider (Keycloak, Auth0, Okta, Authentik, etc.).')
output oidcCallbackUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}/signin-oidc'

@description('Add THIS exact URL as an Allowed Post-Logout Redirect URI in your OIDC provider.')
output oidcPostLogoutRedirectUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}/signout-callback-oidc'

@description('Fully qualified domain name of the provisioned MySQL Flexible Server.')
output mysqlServerFqdn string = mysqlServer.properties.fullyQualifiedDomainName
