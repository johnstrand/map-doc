# Azure Bicep Deployment Samples for MapDoc

This folder contains four ready-to-deploy Bicep templates covering every supported MapDoc database provider and authentication mode. Every parameter is documented with exact Portal navigation paths, format examples, and Bicep outputs for your IdP redirect URIs.

## Scenario Comparison

| Scenario | Hosting | Database | Authentication | Best For |
| :--- | :--- | :--- | :--- | :--- |
| [`appservice-mssql-easyauth`](appservice-mssql-easyauth/main.bicep) | Azure App Service (Linux) | Azure SQL Database (`SqlServer`) | Azure Easy Auth v2 (`EasyAuth` + Entra ID) | Enterprise Azure PaaS with platform-edge auth |
| [`aca-postgres-entra`](aca-postgres-entra/main.bicep) | Azure Container Apps | PostgreSQL Flexible Server (`PostgreSql`) | In-app Microsoft Entra ID (`EntraId`) | Modern container hosting with native Entra login |
| [`aca-mysql-oidc`](aca-mysql-oidc/main.bicep) | Azure Container Apps | MySQL Flexible Server (`MySql`) | In-app Generic OIDC (`Oidc`) | Keycloak, Auth0, Okta, Authentik, or any OIDC IdP |
| [`aca-sqlite-minimal`](aca-sqlite-minimal/main.bicep) | Azure Container Apps (1 replica) | SQLite on Azure Files (`Sqlite`) | Open (`None`, optional Entra/OIDC) | Low-cost sandbox, PoC, or internal demo |

---

## Where to Find Every Auth & Database Value

### 1. Microsoft Entra ID (`entraTenantId`, `entraClientId`, `entraClientSecret`)
1. Open **Azure Portal → Microsoft Entra ID → Overview**:
   - Copy **Tenant ID** (GUID) → `entraTenantId`.
2. Go to **Microsoft Entra ID → App registrations → + New registration**:
   - Name: `MapDoc`
   - Supported account types: **Accounts in this organizational directory only** (Single tenant).
   - Redirect URI (**Web**): you can add it after deployment using the Bicep output:
     - **App Service Easy Auth** (`appservice-mssql-easyauth`): add the `easyAuthCallbackUrl` output (`https://<webAppName>.azurewebsites.net/.auth/login/aad/callback`) **and** enable **ID tokens** under *Implicit grant and hybrid flows*.
     - **Container Apps Entra ID** (`aca-postgres-entra`): add the `entraRedirectUri` output (`https://<aca-fqdn>/signin-oidc`), and optionally `entraPostLogoutRedirectUri` (`https://<aca-fqdn>/signout-callback-oidc`).
3. On the App Registration **Overview** page:
   - Copy **Application (client) ID** (GUID) → `entraClientId`.
4. Go to **Certificates & secrets → + New client secret**:
   - Copy the **Value** column immediately (not the *Secret ID* column!) → pass as `--parameters entraClientSecret=...`.

### 2. Generic OpenID Connect (`oidcAuthority`, `oidcClientId`, `oidcClientSecret`)
- **`oidcAuthority`**: The base OIDC Issuer URL **without** `/.well-known/openid-configuration`. You can verify you have the exact right URL by visiting `<oidcAuthority>/.well-known/openid-configuration` in a browser and confirming it returns JSON discovery metadata:
  - **Keycloak**: `https://keycloak.example.com/realms/my-realm`
  - **Auth0**: `https://my-tenant.us.auth0.com`
  - **Okta**: `https://my-org.okta.com/oauth2/default`
  - **Authentik**: `https://auth.example.com/application/o/mapdoc/`
  - **Google**: `https://accounts.google.com`
- **Redirect / Callback URIs** in your IdP:
  - Allowed Redirect / Callback URI: `oidcCallbackUrl` output (`https://<aca-fqdn>/signin-oidc`)
  - Allowed Post-Logout Redirect URI: `oidcPostLogoutRedirectUrl` output (`https://<aca-fqdn>/signout-callback-oidc`)

### 3. Access Control & First Admin User (`allowAnyAuthenticatedUser`, `allowAuthenticatedUserAccessRequest`, `initialAdminEmail`)
- **`allowAnyAuthenticatedUser = false`** (default): Allowlist mode — only users present in MapDoc's `Users` table (managed by Admins on `/users`) can access the app.
- **`allowAuthenticatedUserAccessRequest = false`** (default): When `allowAnyAuthenticatedUser = false`, setting this to `true` lets authenticated non-users click **Request Access** (with an optional note) instead of hitting a dead-end denial; Admins review requests in **Users → Grants** and **Denied Grants**.
- **`allowAnyAuthenticatedUser = true`**: Any user who successfully authenticates with your IdP is auto-provisioned as a standard `User` on first login (Admins can still disable individual users on `/users`).
- **`initialAdminEmail`**: Optional comma-separated email(s) pre-seeded as `Admin` on startup. If left blank (`''`), the very first authenticated user who signs in is shown a one-time **Claim Initial Admin** screen at `/setup` (automatically locked once any user exists in the `Users` table).

---

## Deploying Any Scenario

Edit the corresponding `main.bicepparam` file with your non-secret settings (`webAppName`/`appName`, `entraTenantId`, `entraClientId`, `oidcAuthority`, etc.), then deploy with `az deployment group create` passing secrets on the CLI (never commit secrets into `.bicepparam`):

### Scenario 1: App Service + Azure SQL + Easy Auth
```bash
az group create --name rg-mapdoc-easyauth --location westeurope
az deployment group create \
  --resource-group rg-mapdoc-easyauth \
  --template-file infra/bicep/appservice-mssql-easyauth/main.bicep \
  --parameters infra/bicep/appservice-mssql-easyauth/main.bicepparam \
  --parameters sqlAdminPassword='<STRONG_SQL_PASSWORD>' entraClientSecret='<ENTRA_CLIENT_SECRET_VALUE>'
```

### Scenario 2: Container Apps + PostgreSQL + Entra ID
```bash
az group create --name rg-mapdoc-aca-pg --location westeurope
az deployment group create \
  --resource-group rg-mapdoc-aca-pg \
  --template-file infra/bicep/aca-postgres-entra/main.bicep \
  --parameters infra/bicep/aca-postgres-entra/main.bicepparam \
  --parameters postgresAdminPassword='<STRONG_PG_PASSWORD>' entraClientSecret='<ENTRA_CLIENT_SECRET_VALUE>'
```

### Scenario 3: Container Apps + MySQL + Generic OIDC
```bash
az group create --name rg-mapdoc-aca-mysql --location westeurope
az deployment group create \
  --resource-group rg-mapdoc-aca-mysql \
  --template-file infra/bicep/aca-mysql-oidc/main.bicep \
  --parameters infra/bicep/aca-mysql-oidc/main.bicepparam \
  --parameters mysqlAdminPassword='<STRONG_MYSQL_PASSWORD>' oidcClientSecret='<OIDC_CLIENT_SECRET>'
```

### Scenario 4: Minimal Container Apps + SQLite (Azure Files)
```bash
az group create --name rg-mapdoc-minimal --location westeurope
az deployment group create \
  --resource-group rg-mapdoc-minimal \
  --template-file infra/bicep/aca-sqlite-minimal/main.bicep \
  --parameters infra/bicep/aca-sqlite-minimal/main.bicepparam
```
