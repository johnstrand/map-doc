using './main.bicep'

// ============================================================================
// Sample parameters for: Minimal Azure Container Apps + SQLite (Azure Files)
// ============================================================================
// Deploy with:
//   az deployment group create \
//     --resource-group rg-mapdoc-minimal \
//     --template-file infra/bicep/aca-sqlite-minimal/main.bicep \
//     --parameters infra/bicep/aca-sqlite-minimal/main.bicepparam

param appName = 'mapdoc-demo'
param fileShareName = 'mapdoc-data'
param seedDemoData = true
