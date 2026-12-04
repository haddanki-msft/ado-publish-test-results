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
  - uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262 # v4.4.0
    with:
      persist-credentials: false
  - uses: actions/setup-dotnet@67a3573c9a986a3f9c594539f4ab511d57bb3ce9 # v4.3.1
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

Set `dry-run: 'true'` to parse results without authenticating to Azure DevOps or
publishing a run. The default is `false`.

See the complete [sample consumer workflow](https://github.com/microsoft/ado-gh-test-action-repo/blob/main/.github/workflows/verify-publish-test-results.yml)
for test execution, OIDC permissions, and publishing configuration. It generates
TRX from two xUnit tests and publishes to its configured Azure DevOps organization
and project on pushes to `main` or manual runs on `main`; it is not a dry-run.

## Requirements

- PowerShell 7 and .NET 10 or newer. The action installs .NET 10 when needed.
- Network access to NuGet, GitHub OIDC, Entra ID, and Azure DevOps for publishing.
- For live publishing, an Entra federated credential matching the **consumer**
  repository and branch, plus Azure DevOps project permissions for the application's
  service principal. No client secret or separate `azure/login` step is required.
- While this repository is private, enable **Settings > Actions > General >
  Access > Accessible from repositories in the 'microsoft' organization**.
  Organization and consumer Actions policies must also allow this action.

Moving the action to this repository does not change the consumer's OIDC identity.

## Retiring old versions

Consumers pin a commit SHA, and GitHub keeps every commit downloadable, so old
versions cannot be removed. Instead, each run reads `version-policy.json` from this
repository's default branch and fails before publishing when it is unsupported:

```json
{
  "minimumVersion": "1.1",
  "blockedRefs": [],
  "message": "Optional text appended to the error."
}
```

- `minimumVersion` is compared with `ActionVersion` in `publish.cs`. Increase
  `ActionVersion` with every release, then raise `minimumVersion` to retire older ones.
- `blockedRefs` lists exact commit SHAs (or refs) to block regardless of version.
- The check only exists in versions that contain it. If the file is missing, the
  run continues; if it cannot be fetched, the run warns and continues.
- `raw.githubusercontent.com` caches files for up to a few minutes, so changes are
  not immediate.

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
