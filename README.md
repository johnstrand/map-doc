# MapDoc

A **.NET 10 Blazor** application for visually designing, validating, and documenting data transformations in the style of Microsoft BizTalk Mapper.

## Features

- **Rich Schema & Type Studio (`/types`)**:
  - Define reusable types organized by **Namespaces** and **Tags**, with compact Type-first navigation, smart abbreviation for long dotted namespaces, and bulk **Rename / Prefix-Replace Namespaces**.
  - Base types: `string`, `boolean`, `number`, `array`, `object` with OpenAPI-grade subtypes (`uuid`, `date`, `time`, `datetime`, `duration`, `uri`, `email`, `base64`, custom formats; `int32`, `int64`, `float`, `double`, `decimal`), plus named and `[Flags]` **Enums**.
  - Recursive **Arrays** (arrays of formatted scalars, arrays of objects, multidimensional arrays) and **Object** references (including **self-referential** and mutually recursive schemas, plus untyped objects).
  - `Nullable` and `Optional` flags on every property, plus **unsaved-changes navigation guards** on editing forms.
  - **Code & Schema Importer**: Infer types and nested schemas from sample payloads or source definitions (JSON, JSON Schema, C#, TypeScript, SQL DDL, Python, Go, XML, GraphQL, Java, Protobuf).
  - **.NET Assembly & Package Importer**: Drag-and-drop (or browse) multiple `.dll`/`.exe` assemblies, optional `.xml` doc files, or `.nupkg`/`.zip` packages incrementally; browse and select types/enums with automatic transitive dependency resolution, closed generic materialization, non-flattening namespace prefix replacement, and graceful handling of missing referenced assemblies via pure ECMA-335 metadata inspection.
  - **Structured Import Preview**: Inspect derived types in collapsible cards with structured property/enum tables, inline nested `Object`/`Object[]` tree expansion, per-type selection checkboxes, dependency warnings, and **Reuse existing** vs **Update existing in-place** collision handling.
- **Preset & Custom Functoids (`/functoids`)**:
  - 40 built-in **Preset Functoids** across Conversion (`ToString`, `ToInt32`, `ToDecimal`, `ParseDate`, `FormatDate`, ...), String (`Concat`, `Substring`, `Split`, ...), Math (`Add`, `Multiply`, `Round`, ...), Logical (`Equals`, `IfThenElse`, `ValueMapping`, `Coalesce`, ...), 0-input Generators (`Constant` supporting both scalars and catalog/flags `Enums`, `UtcNow`, `Today`, `NewUuid`), and Collection aggregators (`Count`, `First`, `Last`, `Join`, `Sum`, `ToArray`).
  - Define reusable **Custom Functoids** with `0..N` or variadic typed/wildcard inputs, `1` output, optional literal configuration fields, and array-aggregation behavior.
- **BizTalk-Style Visual Mapper Studio (`/mappings/{id}`)**:
  - **3-Pane Split Stage**: Collapsible Source Type tree (left), interactive 60fps SVG Bézier wire & Functoid canvas (center), and Target Type tree (right).
  - **Grid Pages**: Organize large transformations across multiple named tabs sharing the same Source and Target trees.
  - **Collapsed Ancestor Roll-up**: Collapsing a tree container automatically rolls child connections up to the visible parent row as dashed indicator wires.
  - **Comments & Annotations**: Attach rich documentation comments to **any property-to-property wire** and **any functoid instance**, plus 1-click *"Insert Functoid on Wire"*.
  - **Static Type & Cardinality Validation**:
    - **Valid**: Identical types and safe scalar widening (`uuid` → `string`, `int32` → `decimal`/`double`).
    - **Warning**: Cross-scalar or narrowing conversions (`int32` → `string`, `datetime` → `date`), `Nullable`/`Optional` → required/non-nullable targets, repeating array item (`N`) → single scalar (`1`) without an aggregator functoid, or multiple wires targeting the same property.
    - **Error**: `Object`/`Array` ↔ `Scalar`, `Object` ↔ `Array`, incompatible named `Object` types, or functoid DAG cycles.
- **Documentation & Catalog Export**:
  - Export transformations to **GitHub-Flavored Markdown (`.md`)** or **Printable HTML Specs**.
  - **Excel (`.xlsx`) Import & Export**: Export single transformations, single/filtered types, or the full catalog as styled multi-sheet `.xlsx` workbooks (`Overview`, `Mappings`, `Types`, `Enums`, `Diagnostics`); download starter `.xlsx` templates; losslessly round-trip exported workbooks; or import hand-authored spreadsheets with automatic nested/array type scaffolding and functoid expression parsing.
  - Export and import portable **`.mapdoc.json`** catalog bundles.

## Running Locally (SQLite)

```powershell
dotnet run --project src/MapDoc.Web
```

In `Development`, MapDoc automatically applies SQLite migrations (`mapdoc.dev.db`), seeds the 40 preset functoids, and populates a demo `OrderToCash.SalesOrder_To_SalesInvoice` transformation across two Grid Pages.

## Running Automated Tests

```powershell
dotnet test
```

- **Unit & SQLite tests** run unconditionally.
- **Testcontainers integration tests** (against real **MSSQL**, **PostgreSQL**, and **MySQL** containers) run automatically when a Docker daemon is available, and auto-skip locally if Docker is stopped. Set `MAPDOC_REQUIRE_DOCKER=true` (used in CI) to enforce Docker availability.

## Versioning, Pull Requests & Releases

`master` is a protected branch — all changes go through a Pull Request with required CI checks ([`.github/workflows/ci.yml`](.github/workflows/ci.yml)):
- **Version Check**: Enforces bumping `<Version>` in [`Directory.Build.props`](Directory.Build.props) before merging. Minor increments until `10`, at which point Minor resets to `0` and Major increments (`0.1.0` → ... → `0.9.0` → `1.0.0` → `1.1.0`). Run the helper script on your feature branch before pushing:

```powershell
./scripts/bump-version.ps1        # bumps Directory.Build.props in place
./scripts/bump-version.ps1 -DryRun # previews the next version
```

- **Unit Tests (SQLite)**
- **Integration Tests** matrix across **SqlServer**, **PostgreSql**, and **MySql** via Testcontainers
- **Docker Build Check**

## Running with Docker (GHCR)

Multi-architecture container images (`linux/amd64` and `linux/arm64`) are built and published to GitHub Container Registry as `ghcr.io/johnstrand/json-map-documenter` via [`.github/workflows/docker-publish.yml`](.github/workflows/docker-publish.yml).

By default, the container uses **MSSQL (`SqlServer`)**. You can dynamically switch the database provider via `Database__Provider` (`SqlServer`/`MSSQL`, `PostgreSql`/`Postgres`, `MySql`, or `Sqlite`) and pass a connection string via `ConnectionStrings__DefaultConnection` (or provider-specific `ConnectionStrings__SqlServer`, `ConnectionStrings__PostgreSql`, `ConnectionStrings__MySql`, `ConnectionStrings__Sqlite`).

### Quick Start (MSSQL — Default)

```bash
docker run -d \
  --name json-map-documenter \
  -p 8080:8080 \
  -e Database__Provider=SqlServer \
  -e "ConnectionStrings__DefaultConnection=Server=tcp:<server>,1433;Initial Catalog=MapDocDb;User ID=<user>;Password=<password>;Encrypt=True;" \
  ghcr.io/johnstrand/json-map-documenter:latest
```

Then open `http://localhost:8080` (a lightweight health check endpoint is exposed at `/health`). To seed the sample `OrderToCash` showcase data on first startup, add `-e Database__SeedDemoData=true`.

### PostgreSQL or MySQL in a Container

```bash
# PostgreSQL
docker run -d \
  --name json-map-documenter \
  -p 8080:8080 \
  -e Database__Provider=PostgreSql \
  -e "ConnectionStrings__DefaultConnection=Host=<host>;Database=mapdoc;Username=<user>;Password=<password>" \
  ghcr.io/johnstrand/json-map-documenter:latest

# MySQL
docker run -d \
  --name json-map-documenter \
  -p 8080:8080 \
  -e Database__Provider=MySql \
  -e "ConnectionStrings__DefaultConnection=Server=<host>;Database=mapdoc;Uid=<user>;Pwd=<password>;" \
  ghcr.io/johnstrand/json-map-documenter:latest
```

### SQLite (Persistent Volume)

```bash
docker run -d \
  --name json-map-documenter \
  -p 8080:8080 \
  -e Database__Provider=Sqlite \
  -v mapdoc-data:/data \
  ghcr.io/johnstrand/json-map-documenter:latest
```

### Using Docker Compose

```bash
docker compose up -d
```

See [`docker-compose.yml`](docker-compose.yml) to customize the database provider, connection string, ports, or demo seeding.

### Publishing Releases & Manual Previews to GHCR

- **Automatic on PR merge to `master`**: [`.github/workflows/docker-publish.yml`](.github/workflows/docker-publish.yml) builds multi-arch images (`linux/amd64` and `linux/arm64`) and pushes `:<version>`, `:<major>.<minor>`, `:latest`, and `:sha-<short>` to `ghcr.io/johnstrand/json-map-documenter`, plus creates Git tag `v<version>` and a GitHub Release.
- **Manual Preview Push**: Run **Release & Publish Container (GHCR)** manually via `workflow_dispatch` from any branch (UI or `gh workflow run docker-publish.yml --ref <branch> -f preview_suffix=preview`) to publish `:<version>-<suffix>.<run_number>` (and optionally `:<suffix>`) without touching `:latest` or creating a GitHub Release.
- Note: On the first push to GHCR, GitHub creates the package as **Private** by default. Open the package's **Package settings** in GitHub to change visibility to **Public** if unauthenticated `docker pull` is desired.

## Authentication & User Access Control

Authentication is optional and defaults to `None` (open access) unless `Auth__Provider` is set to one of:
- `EasyAuth` — trusts Azure App Service / Container Apps Easy Auth headers (`X-MS-CLIENT-PRINCIPAL*`).
- `EntraId` — in-app Microsoft Entra ID OIDC (`Auth__EntraId__TenantId`, `ClientId`, optional `ClientSecret`).
- `Oidc` — any standard OpenID Connect provider (`Auth__Oidc__Authority`, `ClientId`, optional `ClientSecret`).

User authorization is backed by the `Users` table (`Admin` / `User` roles and `IsEnabled`):
- **Allowlist mode** (`Auth__AllowAnyAuthenticatedUser=false`, default): only registered users can access MapDoc; Admins manage users on `/users`.
- **Self-service access requests** (`Auth__AllowAuthenticatedUserAccessRequest=false`, default): when set to `true` in allowlist mode, authenticated non-users can request access (with an optional note), and Admins can **Grant** or **Deny** requests in `/users` (**Grants** / **Denied Grants** tabs). Denied users cannot re-apply unless an Admin deletes their denied record or manually adds/grants them.
- **Open-tenant mode** (`Auth__AllowAnyAuthenticatedUser=true`): any authenticated user is auto-provisioned as `User` on first login (and Admins can still disable accounts).
- **First Admin setup**: set `Auth__InitialAdminEmail` (comma-separated emails) to seed initial Admins at startup, or leave it blank so the very first authenticated user can claim Admin on the one-time `/setup` screen.

## Deploying to Azure (Bicep Samples)

Ready-to-deploy, thoroughly documented Azure Bicep templates (App Service + Azure SQL + Easy Auth, Container Apps + PostgreSQL + Entra ID, Container Apps + MySQL + Generic OIDC, and Minimal Container Apps + SQLite) live in [`infra/bicep/README.md`](infra/bicep/README.md).

## Deploying with Azure SQL Server

In `Production` (`ASPNETCORE_ENVIRONMENT=Production`), `appsettings.Production.json` switches `Database:Provider` to `SqlServer` and disables demo sample seeding (only Preset Functoids are seeded).

Provide your Azure SQL connection string via configuration or Azure App Service settings (supports Managed Identity via `Authentication=Active Directory Default`):

```json
{
  "Database": {
    "Provider": "SqlServer",
    "AutoMigrate": true,
    "SeedDemoData": false
  },
  "ConnectionStrings": {
    "SqlServer": "Server=tcp:<server>.database.windows.net,1433;Initial Catalog=MapDocDb;Authentication=Active Directory Default;Encrypt=True;"
  }
}
```

### Generating New EF Core Migrations (Multi-Provider)

```powershell
# SQLite (Local Development)
$env:Database__Provider='Sqlite'
dotnet tool run dotnet-ef migrations add <MigrationName> --project src/MapDoc.Migrations.Sqlite --startup-project src/MapDoc.Web

# SQL Server (MSSQL)
$env:Database__Provider='SqlServer'
dotnet tool run dotnet-ef migrations add <MigrationName> --project src/MapDoc.Migrations.SqlServer --startup-project src/MapDoc.Web

# PostgreSQL
$env:Database__Provider='PostgreSql'
dotnet tool run dotnet-ef migrations add <MigrationName> --project src/MapDoc.Migrations.PostgreSql --startup-project src/MapDoc.Web

# MySQL
$env:Database__Provider='MySql'
dotnet tool run dotnet-ef migrations add <MigrationName> --project src/MapDoc.Migrations.MySql --startup-project src/MapDoc.Web
```
