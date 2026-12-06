# Publish Test Results to Azure DevOps

A GitHub Action that parses TRX, JUnit, NUnit, xUnit or CTest result files and
publishes them as test runs in Azure DevOps Test Plans.

## Usage

Pin the action to a reviewed commit SHA:

```yaml
permissions:
  contents: read
  id-token: write   # required for OIDC authentication

steps:
  - uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262 # v4
    with:
      persist-credentials: false
  - name: Run tests
    id: tests
    run: dotnet test --logger trx --results-directory TestResults
  - name: Publish test results
    uses: haddanki-msft/ado-publish-test-results@REPLACE_WITH_REVIEWED_COMMIT_SHA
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

The `if:` condition publishes results even when the test step fails.

### Inputs

| Input | Default | Description |
|---|---|---|
| `results-dir` | `.` | Folder searched recursively for result files. |
| `pattern` | `*.trx` | File name pattern, such as `*.trx` or `TEST-*.xml`. |
| `test-runner` | `VSTest` | Result format: `VSTest` (TRX), `JUnit`, `NUnit`, `XUnit` or `CTest`. |
| `if-no-files-found` | `error` | `error`, `warn` or `ignore` when no files match. |
| `collection-url` | | Organization URL, such as `https://dev.azure.com/contoso`. Required unless `dry-run` is `true`. |
| `project` | | Azure DevOps project. Required unless `dry-run` is `true`. |
| `run-title` | `GitHub <repository> run <run ID>` | Test run title. |
| `client-id` | | Entra application (client) ID. Required for OIDC. |
| `tenant-id` | | Entra tenant ID. Required for OIDC. |
| `dry-run` | `false` | Parse the files without calling Azure DevOps. |

### Outputs

| Output | Description |
|---|---|
| `run-id` | ID of the first published test run. |
| `run-url` | URL of the first published test run. |
| `setup-seconds` | Seconds spent restoring NuGet packages and compiling. |

## Authentication

**OIDC (recommended).** The action exchanges the job's GitHub OIDC token for an
Entra access token. No secret is stored.

1. Create an Entra application and add a federated credential for the consumer
   repository, with issuer `https://token.actions.githubusercontent.com`, audience
   `api://AzureADTokenExchange` and a subject such as
   `repo:<owner>/<repo>:ref:refs/heads/main`.
2. Add the application's service principal to the Azure DevOps organization and
   grant it permission to create test runs in the project.
3. Give the job `id-token: write` and pass `client-id` and `tenant-id`.

**Access token.** When the `ADO_ACCESS_TOKEN` environment variable is set, the
action uses it instead of OIDC and ignores `client-id` and `tenant-id`:

```yaml
    env:
      ADO_ACCESS_TOKEN: ${{ secrets.ADO_ACCESS_TOKEN }}
```

Use a short-lived token with the narrowest scope. The token is masked in logs.

## Behavior

- Runs are build-less. Each run's comment records the GitHub repository, workflow,
  run, commit and runner, and links back to the workflow run.
- Requests to Azure DevOps use the User-Agent
  `GitHubActions-TestPublisher/<version>`.
- Before publishing, the action checks that the token is accepted and the project is
  visible, so a wrong token, organization or project fails with a specific error.
- When Azure DevOps rejects a request with HTTP 403, or Ta fails to create a run, the
  error explains why instead of only reporting that no run was published.
- Ta library warnings and errors appear as workflow annotations.
- The job summary lists the parsed results and links to each published run.
- GitHub OIDC and Entra requests are retried on network errors, HTTP 429 and HTTP 5xx.
- Cancelling the workflow stops publishing.

### Exit codes

| Publisher exit | Action result | Meaning |
|---|---|---|
| `0` | Success | Published (or dry run) with no failed tests. |
| `2` | Success with a warning | Published, but the run contains failed tests. The test step owns job failure. |
| Other | Failure | Invalid input, authentication failure, publishing error or unsupported version. |

## Requirements

- PowerShell 7 and the .NET 10 SDK or newer. The action installs .NET 10 when it is missing.
- Network access to NuGet, GitHub OIDC, Entra ID, `raw.githubusercontent.com` and Azure DevOps.
- GitHub-hosted or self-hosted runners on Linux, Windows or macOS.

## Retiring old versions

Consumers pin a commit SHA, and GitHub keeps every commit downloadable, so old
versions cannot be removed. Instead, each run reads `version-policy.json` from this
repository's default branch and fails before publishing when its version is unsupported:

```json
{
  "minimumVersion": "1.2",
  "blockedRefs": [],
  "message": "Optional text appended to the error."
}
```

- `minimumVersion` is compared with `ActionVersion` in `publish.cs`. Increase
  `ActionVersion` with every release, then raise `minimumVersion` to retire older ones.
- `blockedRefs` lists exact commit SHAs or refs to block regardless of version.
- Only versions that contain the check enforce it. If the file is missing, the run
  continues; if it cannot be fetched or parsed, the run warns and continues.
- `raw.githubusercontent.com` caches files for a few minutes, so changes are not immediate.

## Troubleshooting

| Error | Fix |
|---|---|
| `GitHub OIDC is unavailable` | Add `permissions: id-token: write` to the job. |
| `AADSTS70021` / `AADSTS700213` | The federated credential subject does not match the repository, branch or environment. |
| `AADSTS53003` | Conditional Access blocks the token. Use an allowed tenant or `ADO_ACCESS_TOKEN`. |
| `No files matched` | Check `results-dir` and `pattern`, or set `if-no-files-found`. |
| `rejected the access token (HTTP 401)` | Check `client-id` and `tenant-id`, add the service principal to the organization, or refresh `ADO_ACCESS_TOKEN`. |
| `Could not connect to an Azure DevOps organization` | Check `collection-url`. |
| `Project '...' was not found` | Check `project` and the identity's access to it. |
| `forbidden to use this Azure DevOps API` | Grant the identity access to the project, including `Create test runs`. |
| `not enabled for this Azure DevOps organization` | GitHub publishing is turned off for the organization. Contact its administrator. |
| `The parser returned no test run data` | `test-runner` does not match the file format. |
| `is no longer supported` / `is blocked` | Pin a newer commit SHA of this action. |

Set the `ACTIONS_STEP_DEBUG` secret or rerun with debug logging to print full exception details.

## Development

`publish.cs` is a .NET 10 file-based app that references
`Microsoft.TeamFoundation.PublishTestResults` through a `#:package` directive.
Run it locally in dry-run mode:

```powershell
$env:PTR_DRY_RUN = 'true'
$env:PTR_RESULTS_DIR = 'samples'
$env:PTR_PATTERN = '*.trx'
dotnet run --file publish.cs
```

The `test` workflow dry-runs the action on Linux, Windows and macOS.