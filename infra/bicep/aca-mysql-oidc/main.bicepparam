using './main.bicep'

// ============================================================================
// Sample parameters for: Azure Container Apps + MySQL + Generic OIDC
// ============================================================================
// Deploy with:
//   az deployment group create \
//     --resource-group rg-mapdoc-aca-mysql \
//     --template-file infra/bicep/aca-mysql-oidc/main.bicep \
//     --parameters infra/bicep/aca-mysql-oidc/main.bicepparam \
//     --parameters mysqlAdminPassword='<STRONG_MYSQL_PASSWORD>' oidcClientSecret='<OIDC_CLIENT_SECRET>'

param appName = 'mapdoc'
param mysqlDatabaseName = 'mapdoc'
param mysqlAdminLogin = 'mapdocadmin'

// Base OIDC Issuer / Authority URL (without /.well-known/openid-configuration):
// - Keycloak:  https://keycloak.example.com/realms/my-realm
// - Auth0:     https://my-tenant.us.auth0.com
// - Okta:      https://my-org.okta.com/oauth2/default
// - Authentik: https://auth.example.com/application/o/mapdoc/
param oidcAuthority = 'https://keycloak.example.com/realms/my-realm'

// Client ID from your OIDC provider's application settings
param oidcClientId = 'mapdoc-web'

// Standard OIDC scopes
param oidcScopes = 'openid profile email'

// false = allowlist only (Users table); true = any authenticated OIDC user is allowed
param allowAnyAuthenticatedUser = false

// true = unknown authenticated users can submit self-service access requests (only applies when allowAnyAuthenticatedUser = false)
param allowAuthenticatedUserAccessRequest = false

// Optional: pre-seed Admin email, or leave '' to claim Admin on first login at /setup
param initialAdminEmail = 'admin@example.com'

param seedDemoData = false
