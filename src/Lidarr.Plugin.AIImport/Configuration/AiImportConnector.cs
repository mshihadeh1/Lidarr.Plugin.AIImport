using FluentValidation.Results;
using System.Globalization;
using Lidarr.Plugin.AIImport.Llm;
using Lidarr.Plugin.AIImport.Workflows;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.ThingiProvider;

namespace Lidarr.Plugin.AIImport.Configuration;

public sealed class AiImportConnector : NotificationBase<AiImportSettings>
{
    private readonly IOpenAiChatClient _client;
    private readonly IAiImportDiscoverWorkflow? _workflow;
    private readonly IStandaloneAiImportWorkflow? _standaloneWorkflow;
    private readonly IAiImportSettingsResolver? _settingsResolver;
    private readonly IAiImportDiscoveryJobService? _discoveryJobs;

    public AiImportConnector(IOpenAiChatClient client)
    {
        _client = client;
    }

    public AiImportConnector(
        IOpenAiChatClient client,
        IAiImportDiscoverWorkflow workflow,
        IAiImportSettingsResolver settingsResolver)
    {
        _client = client;
        _workflow = workflow;
        _settingsResolver = settingsResolver;
    }

    public AiImportConnector(
        IOpenAiChatClient client,
        IAiImportDiscoverWorkflow workflow,
        IStandaloneAiImportWorkflow standaloneWorkflow,
        IAiImportSettingsResolver settingsResolver)
        : this(client, workflow, settingsResolver)
    {
        _standaloneWorkflow = standaloneWorkflow;
    }

    public AiImportConnector(
        IOpenAiChatClient client,
        IAiImportDiscoverWorkflow workflow,
        IStandaloneAiImportWorkflow standaloneWorkflow,
        IAiImportSettingsResolver settingsResolver,
        IAiImportDiscoveryJobService discoveryJobs)
        : this(client, workflow, standaloneWorkflow, settingsResolver)
    {
        _discoveryJobs = discoveryJobs;
    }

    public override string Name => "AI Import";
    public override string Link => "https://github.com/mshihadeh1/Lidarr.Plugin.AIImport";
    public override ProviderMessage Message => new(
        "Strict-hardlink import for Lidarr 3.1.2.4913. YOLO mode is standing authorization for unattended verified imports.",
        ProviderMessageType.Info);

    public override ValidationResult Test()
    {
        try
        {
            _client.TestConnectionAsync(Settings, CancellationToken.None).GetAwaiter().GetResult();
            return new ValidationResult();
        }
        catch (Exception ex)
        {
            return new ValidationResult(new[]
            {
                new ValidationFailure(string.Empty, $"Unable to connect to the OpenAI-compatible endpoint: {Sanitize(ex.Message, Settings.ApiKey)}")
            });
        }
    }

    public override object RequestAction(string action, IDictionary<string, string> query)
    {
        if (action == "startOAuth")
            return new { oauthUrl = WorkspaceUrl(query) };
        if (action == "getOAuthToken")
            return new Dictionary<string, string>();

        var allowed = action is "discover" or "discover-start" or "discover-retry" or "discover-resume" or "discover-status" or "discover-stop" or "add-library" or "manual-map" or "approve" or "execute" or "reconcile" or "status" or "history" or "rollback";
        if (!allowed)
        {
            throw new ArgumentException("Unknown AI Import action.", nameof(action));
        }

        if (_workflow is null || _settingsResolver is null)
        {
            throw new InvalidOperationException("Standalone discovery services are unavailable.");
        }

        if (action is "discover-start" or "discover-retry" or "discover-resume" or "discover-status" or "discover-stop")
        {
            if (_discoveryJobs is null)
                throw new InvalidOperationException("Server-side discovery job services are unavailable.");
            if (action == "discover-start") return _discoveryJobs.Start(Definition.Id);
            if (action == "discover-retry") return _discoveryJobs.RestartAfterIndeterminate(Definition.Id);
            if (action == "discover-resume") return _discoveryJobs.RestartAfterStopped(Definition.Id);
            if (action == "discover-stop") return _discoveryJobs.RequestStop(Definition.Id);
            var current = _discoveryJobs.GetLatest(Definition.Id);
            if (current is not null) return current;
            return new { state = "none" };
        }

        // Definition and query are request-controlled on the provider action route.
        // Only persisted, enabled settings are allowed to reach the workflow or LLM.
        var savedSettings = _settingsResolver.ResolveEnabled(Definition.Id);
        if (action == "discover") return _workflow.Discover(savedSettings);
        if (_standaloneWorkflow is null)
            throw new InvalidOperationException("Standalone approval and execution services are unavailable.");
        return action switch
        {
            "add-library" => _standaloneWorkflow.AddLibraryEntities(
                RequiredQuery(query, "analysisId"), RequiredPositiveInt(query, "rootFolderId"),
                RequiredPositiveInt(query, "qualityProfileId"), RequiredPositiveInt(query, "metadataProfileId"),
                RequiredQuery(query, "libraryConfirmation")),
            "manual-map" => _standaloneWorkflow.CreateManualMapping(
                RequiredQuery(query, "analysisId"), RequiredPositiveInt(query, "releaseId"),
                RequiredQuery(query, "mappings"), RequiredQuery(query, "reviewConfirmation")),
            "approve" => _standaloneWorkflow.Approve(RequiredQuery(query, "analysisId")),
            "execute" => _standaloneWorkflow.Execute(
                RequiredQuery(query, "approvalId"), RequiredQuery(query, "executeConfirmation")),
            "reconcile" => ReconcileResponse(_standaloneWorkflow.Reconcile(RequiredQuery(query, "approvalId"))),
            "status" => _standaloneWorkflow.Status(RequiredQuery(query, "approvalId")),
            "history" => _standaloneWorkflow.ReviewImports(),
            "rollback" => _standaloneWorkflow.Rollback(
                RequiredQuery(query, "approvalId"), RequiredQuery(query, "rollbackConfirmation")),
            _ => throw new ArgumentException("Unknown AI Import action.", nameof(action))
        };
    }

    internal static object ReconcileResponse(Execution.ImportReconciliationResult result) => new
    {
        result.Status, result.VerifiedFiles, result.Message,
        Files = result.Files?.Select(f => new
        {
            f.HistoryId, f.SourceId, f.TrackFileId, f.TrackId, f.SourcePath, f.SourceDevice,
            f.SourceInode, f.ImportedPath, f.Size, QualityJson = f.Quality.ToJsonString(),
            f.IndexerFlags, f.DestinationDevice, f.DestinationInode
        }).ToArray()
    };

    private string WorkspaceUrl(IDictionary<string, string> query)
    {
        if (Definition.Id <= 0)
            throw new InvalidOperationException("Save the AI Import provider before opening its workspace.");
        var callbackUrl = RequiredQuery(query, "callbackUrl");
        if (!Uri.TryCreate(callbackUrl, UriKind.Absolute, out var callback) ||
            callback.Scheme is not ("http" or "https") ||
            !callback.AbsolutePath.EndsWith("/oauth.html", StringComparison.Ordinal))
            throw new ArgumentException("The callbackUrl must be Lidarr's OAuth callback path.", nameof(query));

        return callback.AbsolutePath[..^"oauth.html".Length] +
               $"plugins/mshihadeh1/ai-import-workspace.html?providerId={Definition.Id}";
    }

    private static string RequiredQuery(IDictionary<string, string> query, string name) =>
        query.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"The {name} query value is required.", nameof(query));

    private static int RequiredPositiveInt(IDictionary<string, string> query, string name) =>
        int.TryParse(RequiredQuery(query, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : throw new ArgumentException($"The {name} query value must be a positive integer.", nameof(query));

    private static string Sanitize(string message, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "unknown error";
        }

        var redacted = string.IsNullOrEmpty(apiKey)
            ? message
            : message.Replace(apiKey, "[REDACTED]", StringComparison.Ordinal);
        return redacted.Length <= 300 ? redacted : redacted[..300];
    }
}
