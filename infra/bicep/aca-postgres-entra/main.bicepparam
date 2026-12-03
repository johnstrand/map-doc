using './main.bicep'

// ============================================================================
// Sample parameters for: Azure Container Apps + PostgreSQL + Entra ID OIDC
// ============================================================================
// Deploy with:
//   az deployment group create \
//     --resource-group rg-mapdoc-aca-pg \
//     --template-file infra/bicep/aca-postgres-entra/main.bicep \
//     --parameters infra/bicep/aca-postgres-entra/main.bicepparam \
//     --parameters postgresAdminPassword='<STRONG_PG_PASSWORD>' entraClientSecret='<ENTRA_CLIENT_SECRET_VALUE>'

param appName = 'mapdoc'
param postgresDatabaseName = 'mapdoc'
param postgresAdminLogin = 'mapdocadmin'

// Entra ID -> Overview -> Tenant ID (replace with your tenant GUID)
param entraTenantId = '11111111-2222-3333-4444-555555555555'

// Entra ID -> App registrations -> <Your App> -> Overview -> Application (client) ID
param entraClientId = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'

// false = allowlist only (Users table); true = any authenticated Entra user gets User role
param allowAnyAuthenticatedUser = false

// true = unknown authenticated users can submit self-service access requests (only applies when allowAnyAuthenticatedUser = false)
param allowAuthenticatedUserAccessRequest = false

// Optional: pre-seed Admin email, or leave '' to claim Admin on first login at /setup
param initialAdminEmail = 'admin@contoso.com'

param seedDemoData = false
