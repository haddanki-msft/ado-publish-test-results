// Latest publicly installable Ta prerelease. A newer listed package is not usable because
// its pinned BlobStore dependency has not been published.
#:package Microsoft.TeamFoundation.PublishTestResults@20.278.1-preview
// Ta resolves 9.0.10 transitively, which is affected by GHSA-846f-f764-76mx and GHSA-2fmv-rv2c-59x7.
#:package System.Security.Cryptography.Pkcs@9.0.21
#:property PublishAot=false
#:property RollForward=Major
#:property SatelliteResourceLanguages=en
#:property TreatWarningsAsErrors=false

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.TestClient.PublishTestResults;
using Microsoft.TeamFoundation.TestManagement.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.OAuth;
using Microsoft.VisualStudio.Services.WebApi;

// Sent to Azure DevOps in the User-Agent and checked against version-policy.json.
// Increase it with every change consumers should move to.
const string ActionVersion = "1.2";
const string AdoResource = "499b84ac-1321-427f-aa17-267ca6975798";
const int ExitTestFailures = 2;

using var cancellation = new CancellationTokenSource();
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);

try
{
    return await RunAsync(cancellation.Token);
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    WorkflowCommand.Write("error", "Publishing was cancelled.");
    return 1;
}
catch (Exception exception)
{
    WorkflowCommand.Write("error", exception.Message);
    if (Env("RUNNER_DEBUG") == "1")
    {
        Console.Error.WriteLine(exception);
    }
    return 1;
}

void Cancel(PosixSignalContext context)
{
    context.Cancel = true;
    cancellation.Cancel();
}

async Task<int> RunAsync(CancellationToken cancellationToken)
{
    await EnforceVersionPolicyAsync(cancellationToken);

    var options = Options.Read();
    var token = Env("ADO_ACCESS_TOKEN");
    if (!options.DryRun)
    {
        if (token.Length > 0)
        {
            Log("Using the access token from ADO_ACCESS_TOKEN.");
        }
        else
        {
            token = await GetAdoTokenAsync(options.ClientId, options.TenantId, cancellationToken);
        }
        WorkflowCommand.Write("add-mask", token);
    }

    var stopwatch = Stopwatch.StartNew();
    var taPackageVersion = GetTaPackageVersion();
    Log($"Action version {ActionVersion}; Ta package {taPackageVersion}.");

    var files = FindResultFiles(options.ResultsDir, options.Pattern);
    if (files.Count == 0)
    {
        var message = $"No files matched '{options.Pattern}' under '{options.ResultsDir}'.";
        switch (options.IfNoFilesFound)
        {
            case "error":
                throw new FileNotFoundException(message);
            case "warn":
                WorkflowCommand.Write("warning", message);
                break;
            default:
                Log(message);
                break;
        }
        WriteOutput("setup-seconds", options.SetupSeconds);
        return 0;
    }
    Log($"{files.Count} {options.Runner} file(s) found.");

    using var trace = new GitHubTraceListener();

    // GitHub has no Azure DevOps build: buildId 0 keeps the run build-less. Platform and
    // configuration must stay empty because Azure DevOps rejects them without a build ID.
    var context = new TestRunContext(null, null, null, 0, null, null, null, options.RunTitle, "GitHubActions");
    ITestResultParser parser = options.Runner switch
    {
        "VSTest" => new TrxResultParser(trace),
        "JUnit" => new JUnitResultParser(trace),
        "NUnit" => new NUnitResultParser(trace),
        "XUnit" => new XUnitResultParser(trace),
        "CTest" => new CTestResultParser(trace),
        _ => throw new UnreachableException(),
    };

    var runData = parser.ParseTestResultFiles(context, files)?.GetTestRunData();
    if (runData is null || runData.Count == 0)
    {
        throw new InvalidOperationException("The parser returned no test run data. Check that test-runner matches the result file format.");
    }
    var parsed = runData.Sum(data => data.TestResults?.Count ?? 0);
    Log($"Parsed {parsed} result(s).");

    var publishedRuns = options.DryRun
        ? []
        : await PublishAsync(options, token, context, runData, trace, cancellationToken);

    stopwatch.Stop();
    var processingLabel = options.DryRun ? "parse" : "parse + publish";
    Log($"{processingLabel} took {stopwatch.Elapsed.TotalSeconds:F1}s.");

    var hasFailures = publishedRuns.Any(run => run.TotalTests != run.PassedTests + run.NotApplicableTests);
    Console.WriteLine(JsonSerializer.Serialize(
        new
        {
            actionVersion = ActionVersion,
            runName = options.RunTitle,
            runner = options.Runner,
            taPackageVersion,
            parsedResults = parsed,
            dryRun = options.DryRun,
            runs = publishedRuns,
            hasFailures,
        },
        new JsonSerializerOptions { WriteIndented = true }));

    WriteOutput("setup-seconds", options.SetupSeconds);
    if (publishedRuns.Count > 0)
    {
        WriteOutput("run-id", publishedRuns[0].Id.ToString(CultureInfo.InvariantCulture));
        WriteOutput("run-url", publishedRuns[0].Url);
    }
    WriteSummary(options, parsed, taPackageVersion, processingLabel, stopwatch.Elapsed.TotalSeconds, publishedRuns);

    if (hasFailures)
    {
        WorkflowCommand.Write("warning", "The published Azure DevOps run contains failed tests.");
        return ExitTestFailures;
    }
    return 0;
}

async Task<List<PublishedRun>> PublishAsync(
    Options options,
    string token,
    TestRunContext context,
    IList<TestRunData> runData,
    GitHubTraceListener trace,
    CancellationToken cancellationToken)
{
    var settings = VssClientHttpRequestSettings.Default.Clone();
    settings.UserAgent.Add(new ProductInfoHeaderValue("GitHubActions-TestPublisher", ActionVersion));

    // Ta swallows publish exceptions, so 403s are recorded from the HTTP pipeline instead.
    var forbidden = new ForbiddenResponseRecorder();
    using var connection = new VssConnection(
        options.CollectionUrl!,
        new VssHttpMessageHandler(new VssOAuthAccessTokenCredential(token), settings),
        [forbidden]);
    await VerifyAccessAsync(connection, forbidden, options, cancellationToken);

    using var publisher = new TestRunPublisher(connection, trace);
    var stopwatch = Stopwatch.StartNew();
    forbidden.Reset();
    var runs = await publisher.PublishTestRunDataAsync(
        context,
        options.Project,
        runData,
        new PublishOptions { IsAddTestRunAttachments = true },
        cancellationToken);
    Log($"Published {runs?.Count ?? 0} run(s) in {stopwatch.Elapsed.TotalSeconds:F1}s.");
    if (runs is null || runs.Count == 0)
    {
        throw new InvalidOperationException(forbidden.Last is { } denied
            ? $"No test run was published. {AccessErrors.DescribeForbidden(denied, options.Project)}"
            : AccessErrors.NoRunPublished(trace.LastPublishFailure));
    }
    if (forbidden.Last is { } partiallyDenied)
    {
        WorkflowCommand.Write("warning", $"Test results were published, but a request was rejected. {AccessErrors.DescribeForbidden(partiallyDenied, options.Project)}");
    }

    var client = connection.GetClient<TestManagementHttpClient>();
    var origin = BuildOrigin();
    var publishedRuns = new List<PublishedRun>();
    foreach (var run in runs)
    {
        // RunCreateModel.Comment is read-only in Ta, so the GitHub identity is stamped after creation.
        // The run already exists at this point, so a failure here must not fail the step.
        forbidden.Reset();
        try
        {
            await client.UpdateTestRunAsync(new RunUpdateModel(comment: origin), options.Project, run.Id, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var reason = forbidden.Last is { } denied ? AccessErrors.DescribeForbidden(denied, options.Project) : exception.Message;
            WorkflowCommand.Write("warning", $"Run {run.Id} was published, but recording its GitHub origin failed: {reason}");
        }

        var published = await client.GetTestRunByIdAsync(options.Project, run.Id, cancellationToken: cancellationToken);
        var url = $"{options.CollectionUrl!.AbsoluteUri.TrimEnd('/')}/{Uri.EscapeDataString(options.Project)}/_testManagement/runs?runId={published.Id}&_a=runCharts";
        publishedRuns.Add(new PublishedRun(
            published.Id,
            published.State,
            published.TotalTests,
            published.PassedTests,
            published.NotApplicableTests,
            url));
    }
    return publishedRuns;
}

// Fails before publishing with an actionable message when the token, organization or project is wrong.
static async Task VerifyAccessAsync(
    VssConnection connection,
    ForbiddenResponseRecorder forbidden,
    Options options,
    CancellationToken cancellationToken)
{
    forbidden.Reset();
    try
    {
        await connection.ConnectAsync(cancellationToken);
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
        throw forbidden.Last is { } denied
            ? new InvalidOperationException(AccessErrors.DescribeForbidden(denied, options.Project), exception)
            : AccessErrors.DescribeConnectFailure(exception, options.CollectionUrl!);
    }
    Log($"Connected as {connection.AuthorizedIdentity?.DisplayName ?? "an unknown identity"}.");

    forbidden.Reset();
    try
    {
        await connection.GetClient<ProjectHttpClient>().GetProject(options.Project);
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
        throw forbidden.Last is { } denied
            ? new InvalidOperationException(AccessErrors.DescribeForbidden(denied, options.Project), exception)
            : AccessErrors.DescribeProjectFailure(exception, options.Project);
    }
}

async Task<string> GetAdoTokenAsync(string clientId, string tenantId, CancellationToken cancellationToken)
{
    var requestUrl = Env("ACTIONS_ID_TOKEN_REQUEST_URL");
    var requestToken = Env("ACTIONS_ID_TOKEN_REQUEST_TOKEN");
    if (requestUrl.Length == 0 || requestToken.Length == 0)
    {
        throw new InvalidOperationException("GitHub OIDC is unavailable. Add 'permissions: id-token: write' to the job.");
    }

    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    var separator = requestUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
    var oidcUrl = $"{requestUrl}{separator}audience={Uri.EscapeDataString("api://AzureADTokenExchange")}";
    using var oidcResponse = await SendWithRetryAsync(
        httpClient,
        () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, oidcUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
            return request;
        },
        "GitHub OIDC token request",
        cancellationToken);
    if (!oidcResponse.IsSuccessStatusCode)
    {
        throw new InvalidOperationException($"GitHub OIDC token request failed with HTTP {(int)oidcResponse.StatusCode}.");
    }

    var assertion = await ReadJsonStringAsync(oidcResponse, "value", cancellationToken)
        ?? throw new InvalidOperationException("The GitHub OIDC token response did not contain a token.");

    var tokenUrl = $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token";
    using var tokenResponse = await SendWithRetryAsync(
        httpClient,
        () => new HttpRequestMessage(HttpMethod.Post, tokenUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["scope"] = $"{AdoResource}/.default",
                ["grant_type"] = "client_credentials",
                ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                ["client_assertion"] = assertion,
            }),
        },
        "Entra token exchange",
        cancellationToken);
    if (!tokenResponse.IsSuccessStatusCode)
    {
        var detail = await ReadJsonStringAsync(tokenResponse, "error_description", cancellationToken);
        throw new InvalidOperationException(
            $"Entra token exchange failed: {(detail is null ? $"HTTP {(int)tokenResponse.StatusCode}" : OneLine(detail))}");
    }

    return await ReadJsonStringAsync(tokenResponse, "access_token", cancellationToken)
        ?? throw new InvalidOperationException("The Entra token response did not contain an access token.");
}

// Pinned commits stay downloadable forever, so each version checks a policy file on the
// action repository's default branch and refuses to run once it is no longer supported.
// The check fails open: an unreachable or malformed policy only produces a warning.
async Task EnforceVersionPolicyAsync(CancellationToken cancellationToken)
{
    var repository = Env("PTR_ACTION_REPOSITORY");
    if (repository.Length == 0)
    {
        return;
    }

    var policyUrl = $"https://raw.githubusercontent.com/{repository}/HEAD/version-policy.json";
    JsonDocument policy;
    try
    {
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await httpClient.GetAsync(policyUrl, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        response.EnsureSuccessStatusCode();
        policy = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }
    catch (Exception exception) when (
        exception is HttpRequestException or JsonException
        || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
    {
        WorkflowCommand.Write("warning", $"Could not check the action version policy at {policyUrl}: {exception.Message}");
        return;
    }

    using (policy)
    {
        var root = policy.RootElement;
        var guidance = root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? $" {message.GetString()}"
            : string.Empty;

        if (root.TryGetProperty("minimumVersion", out var minimum)
            && minimum.ValueKind == JsonValueKind.String
            && Version.TryParse(minimum.GetString(), out var minimumVersion)
            && Version.Parse(ActionVersion) < minimumVersion)
        {
            throw new InvalidOperationException(
                $"Action version {ActionVersion} is no longer supported (minimum {minimumVersion}). Pin a newer commit SHA of {repository}.{guidance}");
        }

        var actionRef = Env("PTR_ACTION_REF");
        if (actionRef.Length > 0
            && root.TryGetProperty("blockedRefs", out var blockedRefs)
            && blockedRefs.ValueKind == JsonValueKind.Array
            && blockedRefs.EnumerateArray().Any(blocked =>
                blocked.ValueKind == JsonValueKind.String
                && string.Equals(blocked.GetString(), actionRef, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Action ref {actionRef} is blocked. Pin a newer commit SHA of {repository}.{guidance}");
        }
    }
}

// Retries network failures, timeouts, HTTP 429 and HTTP 5xx with exponential backoff.
async Task<HttpResponseMessage> SendWithRetryAsync(
    HttpClient httpClient,
    Func<HttpRequestMessage> createRequest,
    string operation,
    CancellationToken cancellationToken)
{
    const int maxAttempts = 3;
    for (var attempt = 1; ; attempt++)
    {
        using var request = createRequest();
        try
        {
            var response = await httpClient.SendAsync(request, cancellationToken);
            var transient = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (!transient || attempt == maxAttempts)
            {
                return response;
            }
            Log($"{operation} returned HTTP {(int)response.StatusCode}; retrying ({attempt}/{maxAttempts - 1}).");
            response.Dispose();
        }
        catch (Exception exception) when (
            attempt < maxAttempts
            && !cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or TaskCanceledException)
        {
            Log($"{operation} failed: {exception.Message}; retrying ({attempt}/{maxAttempts - 1}).");
        }
        await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken);
    }
}

static async Task<string?> ReadJsonStringAsync(HttpResponseMessage response, string property, CancellationToken cancellationToken)
{
    try
    {
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
    }
    catch (JsonException)
    {
        return null;
    }
}

static List<string> FindResultFiles(string resultsDir, string pattern) =>
    Directory.Exists(resultsDir)
        ? Directory.EnumerateFiles(resultsDir, pattern, SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .OrderBy(file => file, StringComparer.Ordinal)
            .ToList()
        : [];

static string GetTaPackageVersion()
{
    var assembly = typeof(TestRunPublisher).Assembly;
    return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? assembly.GetName().Version?.ToString()
        ?? "unknown";
}

static string BuildOrigin()
{
    var server = Env("GITHUB_SERVER_URL", "https://github.com");
    var repo = Env("GITHUB_REPOSITORY", "local");
    var runId = Env("GITHUB_RUN_ID", "0");
    return string.Join("; ",
        "source=GitHubActions",
        $"repo={repo}",
        $"workflow={Env("GITHUB_WORKFLOW")}",
        $"job={Env("GITHUB_JOB")}",
        $"runId={runId}",
        $"attempt={Env("GITHUB_RUN_ATTEMPT", "1")}",
        $"ref={Env("GITHUB_REF")}",
        $"sha={Env("GITHUB_SHA")}",
        $"event={Env("GITHUB_EVENT_NAME")}",
        $"runner={Env("RUNNER_ENVIRONMENT")}/{Env("RUNNER_OS")}-{Env("RUNNER_ARCH")}",
        $"url={server}/{repo}/actions/runs/{runId}");
}

static void WriteSummary(
    Options options,
    int parsed,
    string packageVersion,
    string processingLabel,
    double processingSeconds,
    IReadOnlyList<PublishedRun> runs)
{
    var summaryPath = Env("GITHUB_STEP_SUMMARY");
    if (summaryPath.Length == 0)
    {
        return;
    }

    var lines = new List<string>
    {
        "### Publish Test Results to Azure DevOps",
        $"- Action version: {ActionVersion}; Ta NuGet package: {OneLine(packageVersion)}",
        $"- Runner: {OneLine(Env("RUNNER_OS", Environment.OSVersion.Platform.ToString()))}-{OneLine(Env("RUNNER_ARCH", RuntimeInformation.ProcessArchitecture.ToString()))}",
        $"- Parsed results: {parsed} ({options.Runner}){(options.DryRun ? " — dry run, nothing published" : string.Empty)}",
        $"- Restore + compile: {OneLine(options.SetupSeconds)}s; {processingLabel}: {processingSeconds:F1}s",
    };
    lines.AddRange(runs.Select(run =>
        $"- Azure DevOps run [{run.Id}]({run.Url}): {OneLine(run.State)}, {run.PassedTests}/{run.TotalTests} passed"));
    AppendFile(summaryPath, string.Join(Environment.NewLine, lines) + Environment.NewLine);
}

static void WriteOutput(string name, string value)
{
    var outputPath = Env("GITHUB_OUTPUT");
    if (outputPath.Length == 0)
    {
        return;
    }

    var delimiter = $"ptr_{Guid.NewGuid():N}";
    AppendFile(outputPath, $"{name}<<{delimiter}{Environment.NewLine}{value}{Environment.NewLine}{delimiter}{Environment.NewLine}");
}

static void Log(string message) => Console.Error.WriteLine($"[ptr] {message}");

static string OneLine(string value) =>
    value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

static void AppendFile(string path, string content) =>
    File.AppendAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

static string Env(string name, string fallback = "") =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

sealed record Options(
    string ResultsDir,
    string Pattern,
    string Runner,
    string IfNoFilesFound,
    bool DryRun,
    Uri? CollectionUrl,
    string Project,
    string RunTitle,
    string ClientId,
    string TenantId,
    string SetupSeconds)
{
    // Validates every input up front so configuration errors fail before any network call.
    public static Options Read()
    {
        if (!bool.TryParse(Get("PTR_DRY_RUN", "false"), out var dryRun))
        {
            throw new ArgumentException("dry-run must be 'true' or 'false'.");
        }

        var ifNoFilesFound = Get("PTR_IF_NO_FILES_FOUND", "error").ToLowerInvariant();
        if (ifNoFilesFound is not ("error" or "warn" or "ignore"))
        {
            throw new ArgumentException("if-no-files-found must be 'error', 'warn' or 'ignore'.");
        }

        var pattern = Get("PTR_PATTERN", "*.trx");
        if (pattern.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new ArgumentException("pattern must be a file name pattern such as '*.trx'; use results-dir for the folder.");
        }

        var project = Get("PTR_PROJECT").Trim();
        var clientId = Get("PTR_CLIENT_ID").Trim();
        var tenantId = Get("PTR_TENANT_ID").Trim();
        Uri? collectionUrl = null;
        if (!dryRun)
        {
            collectionUrl = ValidateCollectionUrl(Get("PTR_COLLECTION_URL").Trim());
            if (project.Length == 0)
            {
                throw new ArgumentException("project is required unless dry-run is 'true'.");
            }
            if (Get("ADO_ACCESS_TOKEN").Length == 0)
            {
                if (!Guid.TryParse(clientId, out _))
                {
                    throw new ArgumentException("client-id must be the Entra application (client) ID that has a federated credential for this repository.");
                }
                if (!Guid.TryParse(tenantId, out _))
                {
                    throw new ArgumentException("tenant-id must be the Entra tenant ID (a GUID).");
                }
            }
        }

        var runTitle = Get("PTR_RUN_TITLE").Trim();
        if (runTitle.Length == 0)
        {
            runTitle = $"GitHub {Get("GITHUB_REPOSITORY", "local")} run {Get("GITHUB_RUN_ID", "0")}";
        }

        return new Options(
            Path.GetFullPath(Get("PTR_RESULTS_DIR", ".")),
            pattern,
            NormalizeRunner(Get("PTR_TEST_RUNNER", "VSTest")),
            ifNoFilesFound,
            dryRun,
            collectionUrl,
            project,
            runTitle,
            clientId,
            tenantId,
            Get("PTR_SETUP_SECONDS", "0.0"));
    }

    static string NormalizeRunner(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "VSTEST" or "TRX" => "VSTest",
            "JUNIT" => "JUnit",
            "NUNIT" => "NUnit",
            "XUNIT" => "XUnit",
            "CTEST" => "CTest",
            _ => throw new ArgumentException($"Unsupported test-runner '{value}'. Use VSTest, JUnit, NUnit, XUnit or CTest."),
        };

    static Uri ValidateCollectionUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort)
        {
            throw new ArgumentException("collection-url must be an Azure DevOps Services HTTPS URL without user information or a custom port.");
        }

        var host = uri.DnsSafeHost;
        const string legacySuffix = ".visualstudio.com";
        var isDevAzure = host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase);
        var isLegacy = host.EndsWith(legacySuffix, StringComparison.OrdinalIgnoreCase)
            && host.Length > legacySuffix.Length
            && !host[..^legacySuffix.Length].Contains('.', StringComparison.Ordinal);
        if (!isDevAzure && !isLegacy)
        {
            throw new ArgumentException("collection-url host must be dev.azure.com or <organization>.visualstudio.com.");
        }
        if (isDevAzure && uri.AbsolutePath.Trim('/').Length == 0)
        {
            throw new ArgumentException("collection-url must include the organization, e.g. https://dev.azure.com/<organization>.");
        }
        return uri;
    }

    static string Get(string name, string fallback = "") =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;
}

sealed class GitHubTraceListener : ConsoleTraceListener
{
    const string PublishFailurePrefix = "Failed to publish test results:";

    public GitHubTraceListener() : base(useErrorStream: true) { }

    // Ta logs publish failures as a trace warning and returns no runs, so the reason is only visible here.
    public string? LastPublishFailure { get; private set; }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
    {
        if (eventType is TraceEventType.Warning or TraceEventType.Error or TraceEventType.Critical)
        {
            var index = message?.IndexOf(PublishFailurePrefix, StringComparison.Ordinal) ?? -1;
            if (index >= 0)
            {
                LastPublishFailure = message![(index + PublishFailurePrefix.Length)..].Trim().TrimEnd('.');
            }
            WorkflowCommand.Write(eventType == TraceEventType.Warning ? "warning" : "error", message ?? string.Empty);
        }
        else
        {
            base.TraceEvent(eventCache, source, eventType, id, message);
        }
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args)
    {
        if (eventType is TraceEventType.Warning or TraceEventType.Error or TraceEventType.Critical)
        {
            var message = args is null ? format : string.Format(CultureInfo.InvariantCulture, format ?? string.Empty, args);
            TraceEvent(eventCache, source, eventType, id, message);
        }
        else
        {
            base.TraceEvent(eventCache, source, eventType, id, format, args);
        }
    }
}

static class WorkflowCommand
{
    public static void Write(string command, string message)
    {
        var escaped = message.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("\r", "%0D", StringComparison.Ordinal)
            .Replace("\n", "%0A", StringComparison.Ordinal);
        Console.WriteLine($"::{command}::{escaped}");
    }
}

sealed record PublishedRun(int Id, string State, int TotalTests, int PassedTests, int NotApplicableTests, string Url);

static class AccessErrors
{
    // Returned by the TCM feature gate when GitHub publishing is disabled for the organization.
    const string GitHubPublisherDisabledTypeKey = "GitHubTestPublisherDisabledException";

    public static Exception DescribeConnectFailure(Exception exception, Uri collectionUrl) =>
        exception is VssUnauthorizedException
            ? Unauthorized(exception)
            : new InvalidOperationException(
                $"Could not connect to an Azure DevOps organization at '{collectionUrl}'. Check collection-url. {Detail(exception)}",
                exception);

    public static Exception DescribeProjectFailure(Exception exception, string project) => exception switch
    {
        VssUnauthorizedException => Unauthorized(exception),
        ProjectDoesNotExistWithNameException or ProjectDoesNotExistException
            or VssServiceResponseException { HttpStatusCode: HttpStatusCode.NotFound } =>
            new InvalidOperationException(
                $"Project '{project}' was not found or is not visible to this identity. Check the project input and the identity's project access.",
                exception),
        _ => new InvalidOperationException($"Could not read project '{project}'. {Detail(exception)}", exception),
    };

    public static string NoRunPublished(string? publishFailure) =>
        string.IsNullOrWhiteSpace(publishFailure)
            ? "Azure DevOps did not create a test run."
            : $"Azure DevOps did not create a test run: {publishFailure}";

    // The TCM feature gate and missing permissions both return 403; the gate is identified by its typeKey.
    public static string DescribeForbidden(ForbiddenResponse denied, string project)
    {
        var source = $"HTTP 403 from {denied.Method} {denied.Path}";
        if (string.Equals(denied.TypeKey, GitHubPublisherDisabledTypeKey, StringComparison.Ordinal))
        {
            return $"Publishing test results from GitHub Actions is not enabled for this Azure DevOps organization ({source}). Contact your Azure DevOps administrator.";
        }

        var server = string.IsNullOrWhiteSpace(denied.Message) ? string.Empty : $" Server message: {denied.Message.Replace('\r', ' ').Replace('\n', ' ').Trim()}";
        return $"The identity is forbidden to use this Azure DevOps API ({source}). Grant it access to project '{project}', including the 'Create test runs' permission (Contributors have it by default).{server}";
    }

    static InvalidOperationException Unauthorized(Exception exception) =>
        new("Azure DevOps rejected the access token (HTTP 401). Check client-id and tenant-id and that the application's service principal is added to the Azure DevOps organization, or that ADO_ACCESS_TOKEN has not expired.",
            exception);

    static string Detail(Exception exception) =>
        (exception.InnerException is null ? exception.Message : $"{exception.Message} {exception.InnerException.Message}").Trim();
}

sealed record ForbiddenResponse(string Method, string Path, string? TypeKey, string? Message);

// Records the most recent 403 so callers can explain it even when the library swallows the exception.
// Only the method and path are kept; the query string is dropped.
sealed class ForbiddenResponseRecorder : DelegatingHandler
{
    ForbiddenResponse? last;

    public ForbiddenResponse? Last => Volatile.Read(ref last);

    public void Reset() => Volatile.Write(ref last, null);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            var (typeKey, message) = await ReadErrorAsync(response, cancellationToken);
            Volatile.Write(ref last, new ForbiddenResponse(
                request.Method.Method,
                request.RequestUri?.AbsolutePath ?? string.Empty,
                typeKey,
                message));
        }
        return response;
    }

    static async Task<(string? TypeKey, string? Message)> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            // Buffer the body so the VSS client can still read it to build its exception.
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? typeKey = null, message = null;
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                if (string.Equals(property.Name, "typeKey", StringComparison.OrdinalIgnoreCase))
                {
                    typeKey = property.Value.GetString();
                }
                else if (string.Equals(property.Name, "message", StringComparison.OrdinalIgnoreCase))
                {
                    message = property.Value.GetString();
                }
            }
            return (typeKey, message);
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
        {
            return (null, null);
        }
    }
}
