using './main.bicep'

// ============================================================================
// Sample parameters for: Azure App Service + Azure SQL + Azure Easy Auth
// ============================================================================
// Deploy with:
//   az deployment group create \
//     --resource-group rg-mapdoc-easyauth \
//     --template-file infra/bicep/appservice-mssql-easyauth/main.bicep \
//     --parameters infra/bicep/appservice-mssql-easyauth/main.bicepparam \
//     --parameters sqlAdminPassword='<STRONG_SQL_PASSWORD>' entraClientSecret='<ENTRA_CLIENT_SECRET_VALUE>'

// Globally unique App Service name -> https://my-org-mapdoc.azurewebsites.net
param webAppName = 'my-org-mapdoc'

// Globally unique Azure SQL Server name -> my-org-mapdoc-sql.database.windows.net
param sqlServerName = 'my-org-mapdoc-sql'
param sqlDatabaseName = 'MapDocDb'
param sqlAdminLogin = 'mapdocadmin'

// Entra ID -> Overview -> Tenant ID (replace with your tenant GUID)
param entraTenantId = '11111111-2222-3333-4444-555555555555'

// Entra ID -> App registrations -> <Your App> -> Overview -> Application (client) ID
param entraClientId = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'

// false = allowlist only (Users table); true = any authenticated Entra user is auto-provisioned as User
param allowAnyAuthenticatedUser = false

// true = unknown authenticated users can submit self-service access requests (only applies when allowAnyAuthenticatedUser = false)
param allowAuthenticatedUserAccessRequest = false

// Optional: seed your first Admin email now, or leave '' to claim Admin on first login at /setup
param initialAdminEmail = 'admin@contoso.com'

param seedDemoData = false
