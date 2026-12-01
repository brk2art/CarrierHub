// The identity GitHub Actions signs in as to run the evaluations: no client secret, only a federated credential.
// Deployed by hand, once, to the resource group that holds DocChat's AI resources (rg-docchat-dev):
// azd doesn't own it, because azd down would delete it with the rest of the environment.

@description('The Azure OpenAI (Foundry) resource the evals call. Same name as PublishAsExisting("docchat-foundry") in AppHost.cs.')
param openAiName string = 'docchat-foundry'

@description('The AI Search service holding the carriers\' terms. Same name as PublishAsExisting("docchat-search-burak") in AppHost.cs.')
param searchName string = 'docchat-search-burak'

@description('The Content Safety resource for --shield. Same name as PublishAsExisting("carrierhub-contentsafety") in AppHost.cs.')
param contentSafetyName string = 'carrierhub-contentsafety'

@description('The repository as GitHub puts it in the OIDC subject: owner@ownerId/name@repoId. The IDs never get reused, so a deleted or renamed repo can\'t be recreated by someone else and inherit this trust.')
param githubRepository string = 'brk2art@5882949/CarrierHub@1428833454'

@description('The GitHub environment the workflow job must run in. Its protection rules decide who can spend model tokens.')
param githubEnvironment string = 'evals'

param location string = resourceGroup().location

// Built-in role IDs are the same in every tenant, so they can be constants.
var openAiUserRoleId = '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd'        // Cognitive Services OpenAI User
var searchIndexReaderRoleId = '1407120a-92aa-4202-b7e9-c0e197c71c8f' // Search Index Data Reader
var cognitiveServicesUserRoleId = 'a97b65f3-24c7-4388-baec-2e87135dc908' // Cognitive Services User

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-carrierhub-ci'
  location: location
}

// Only a job in this repo that runs in this environment gets a token. Any workflow can name the environment,
// so the environment's protection rules (reviewers, allowed branches) are what actually guard the spending.
resource github 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: identity
  name: 'github-${githubEnvironment}'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: 'repo:${githubRepository}:environment:${githubEnvironment}'
    audiences: [
      'api://AzureADTokenExchange'
    ]
  }
}

resource openAi 'Microsoft.CognitiveServices/accounts@2024-10-01' existing = {
  name: openAiName
}

resource search 'Microsoft.Search/searchServices@2023-11-01' existing = {
  name: searchName
}

resource contentSafety 'Microsoft.CognitiveServices/accounts@2024-10-01' existing = {
  name: contentSafetyName
}

// Each role is scoped to one resource, not the resource group: the group also holds DocChat's other resources,
// which CI has no business reaching.
// The names are built from IDs known before deployment (not principalId, which only exists after), so a second
// deployment computes the same names and changes nothing.
// principalType is set because a new identity may not have replicated yet; without it the assignment can fail.

resource openAiUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(openAi.id, identity.id, openAiUserRoleId)
  scope: openAi
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', openAiUserRoleId)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource searchReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(search.id, identity.id, searchIndexReaderRoleId)
  scope: search
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', searchIndexReaderRoleId)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource contentSafetyUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(contentSafety.id, identity.id, cognitiveServicesUserRoleId)
  scope: contentSafety
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', cognitiveServicesUserRoleId)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// What azure/login needs (client-id, tenant-id). None of them is a secret.
output clientId string = identity.properties.clientId
output tenantId string = identity.properties.tenantId
output principalId string = identity.properties.principalId
