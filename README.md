# Publish Test Results to Azure DevOps (POC)

GitHub Action that parses TRX, JUnit, NUnit, xUnit, or CTest results and publishes
them to Azure DevOps Test Plans using GitHub OIDC and an Entra application.

This is the existing Publish Test Results POC, imported without implementation
changes from `microsoft/azure-devops-github-action` commit
`8b8e8a2db18cbb0c29fde4a453b067ac550826db`. It is not a production-readiness or
security approval.

## Usage

The action lives at the repository root. Pin consumers to a reviewed commit SHA:

```yaml
permissions:
  contents: read
  id-token: write

steps:
  - uses: actions/checkout@v4
    with:
      persist-credentials: false
  - uses: actions/setup-dotnet@v4
    with:
      dotnet-version: '10.0.x'
  - name: Run tests
    id: tests
    run: dotnet test --logger trx --results-directory TestResults
  - uses: microsoft/publish-test-result-action@REPLACE_WITH_REVIEWED_COMMIT_SHA
    if: ${{ !cancelled() && steps.tests.outcome != 'skipped' }}
    with:
      results-dir: TestResults
      pattern: '*.trx'
      test-runner: VSTest
      collection-url: ${{ vars.ADO_COLLECTION_URL }}
      project: ${{ vars.ADO_PROJECT }}
      client-id: ${{ vars.ADO_CLIENT_ID }}
      tenant-id: ${{ vars.ADO_TENANT_ID }}
```

The action always publishes results. `collection-url` and `project` are required.
`client-id` and `tenant-id` are required for OIDC authentication; they can be
omitted when an existing Azure DevOps access token is supplied through the
`ADO_ACCESS_TOKEN` environment variable.

See the complete [sample consumer workflow](https://github.com/microsoft/ado-gh-test-action-repo/blob/main/.github/workflows/verify-publish-test-results.yml)
for test execution, OIDC permissions, and publishing configuration. It generates
TRX from two xUnit tests and publishes to its configured Azure DevOps organization
and project on pushes to `main` or manual runs on `main`.

## Requirements

- PowerShell 7 and .NET 10 or newer. The action installs .NET 10 when needed.
- Network access to NuGet, GitHub OIDC, Entra ID, and Azure DevOps for publishing.
- For OIDC authentication, an Entra federated credential matching the **consumer**
  repository and branch, plus Azure DevOps project permissions for the application's
  service principal. No client secret or separate `azure/login` step is required.
- While this repository is private, enable **Settings > Actions > General >
  Access > Accessible from repositories in the 'microsoft' organization**.
  Organization and consumer Actions policies must also allow this action.

Moving the action to this repository does not change the consumer's OIDC identity.

## Implementation

`action.yml` restores and compiles `publish.cs` using
`Microsoft.TeamFoundation.PublishTestResults@20.278.1-preview`, pinned in the
`#:package` directive of `publish.cs`.

The publisher creates build-less Azure DevOps test runs, records the GitHub run
identity in their comments, and exposes `run-url` and `setup-seconds` outputs.
The publisher returns exit code `2` when publishing succeeds but the published
results contain failed tests. The action maps this to success and emits a workflow
warning: the test step remains responsible for failing the job when tests fail.
Other nonzero publisher exit codes still fail the action. The usage example runs
the publisher even after a test failure, unless the workflow was cancelled or the
test step was skipped.

Ta library warnings and errors appear as GitHub workflow annotations. An
annotation alone does not change the action's exit status.
