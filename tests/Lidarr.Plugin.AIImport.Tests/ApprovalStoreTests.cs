using System.Text.Json;
using Lidarr.Plugin.AIImport.Approval;
using Lidarr.Plugin.AIImport.Filesystem;
using System.Text.Json.Nodes;

namespace Lidarr.Plugin.AIImport.Tests;

[TestFixture]
public sealed class ApprovalStoreTests
{
    [Test]
    public async Task Pending_or_indeterminate_import_sources_are_durably_rejected_from_later_batches()
    {
        using var temp = new TempDirectory();
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"));
        var plan = new ApprovedImportPlan(
            "analysis", "download-1", 5, 10, 101, "safety",
            [new ApprovedImportFile(
                "source-1", 77, "/downloads/track.flac", 1001,
                new JsonObject { ["quality"] = new JsonObject { ["id"] = 1 } },
                0, "download-1", 123,
                new FileIdentity(1, 2, 123, 1, 0, 1, 0, 0x1A4, 1000, 1000, 2))],
            "/library");
        var created = await store.CreateAsync("analysis", JsonSerializer.SerializeToElement(plan),
            TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis", CancellationToken.None);

        var pending = await new ApprovalStore(Path.Combine(temp.Path, "approvals.json"))
            .GetRejectedImportSourcesAsync(CancellationToken.None);
        await store.CompleteAsync(created.ApprovalId, ApprovalState.Indeterminate, "unknown", CancellationToken.None);
        var indeterminate = await store.GetRejectedImportSourcesAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(pending, Does.Contain("queue:download-1"));
            Assert.That(indeterminate, Does.Contain("queue:download-1"));
        });
    }

    [Test]
    public async Task Persists_verified_activity_cleanup_outcome_on_the_owning_import_record()
    {
        using var temp = new TempDirectory();
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"));
        var plan = new ApprovedImportPlan(
            "analysis", "download-1", 5, 10, 101, "safety",
            [new ApprovedImportFile(
                "source-1", 77, "/downloads/track.flac", 1001,
                new JsonObject { ["quality"] = new JsonObject { ["id"] = 1 } },
                0, "download-1", 123,
                new FileIdentity(1, 2, 123, 1, 0, 1, 0, 0x1A4, 1000, 1000, 2))],
            "/library");
        var created = await store.CreateAsync("analysis", JsonSerializer.SerializeToElement(plan),
            TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis", CancellationToken.None);
        await store.CompleteAsync(created.ApprovalId, ApprovalState.Succeeded, "verified", CancellationToken.None);

        await store.BeginActivityCleanupAsync("download-1", CancellationToken.None);
        await store.CompleteActivityCleanupAsync("download-1", true, "verified absent", CancellationToken.None);
        var record = await store.GetAsync(created.ApprovalId, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(record!.ActivityCleanupStartedAt, Is.Not.Null);
            Assert.That(record.ActivityCleanupCompletedAt, Is.Not.Null);
            Assert.That(record.ActivityCleanupOutcome, Is.EqualTo("verified absent"));
        });
    }

    [Test]
    public async Task Rolled_back_source_audit_survives_store_restart_for_scan_suppression()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "approvals.json");
        var store = new ApprovalStore(path);
        var (created, evidence) = await CreateReconciledImportAsync(store, "download-1");
        await store.BeginRollbackAsync(created.ApprovalId, CancellationToken.None);
        await store.CompleteRollbackAsync(created.ApprovalId, true, "rolled back", CancellationToken.None);

        var audits = await new ApprovalStore(path).GetImportSourceAuditsAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(audits, Has.Count.EqualTo(1));
            Assert.That(audits[0].State, Is.EqualTo(ApprovalState.RolledBack));
            Assert.That(audits[0].Approved.SourcePath, Is.EqualTo(evidence.SourcePath));
            Assert.That(audits[0].Reconciled.SourceInode, Is.EqualTo(evidence.SourceInode));
        });
    }

    [Test]
    public async Task Rollback_cannot_start_while_activity_cleanup_is_unverified()
    {
        using var temp = new TempDirectory();
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"));
        var (created, _) = await CreateReconciledImportAsync(store, "download-1");
        await store.BeginActivityCleanupAsync("download-1", CancellationToken.None);

        Assert.ThrowsAsync<ApprovalReplayException>(() =>
            store.BeginRollbackAsync(created.ApprovalId, CancellationToken.None));
    }

    [Test]
    public async Task Waits_for_cross_process_lock_before_reading_state()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "approvals.json");
        var store = new ApprovalStore(path);
        var created = await store.CreateAsync("analysis", JsonDocument.Parse("{}").RootElement.Clone(),
            TimeSpan.FromMinutes(15), CancellationToken.None);
        await using var blocker = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var authentication = store.AuthenticateAsync(created.ApprovalId, created.Token, CancellationToken.None);
        await Task.Delay(100);
        Assert.That(authentication.IsCompleted, Is.False);

        await blocker.DisposeAsync();
        var record = await authentication;
        Assert.That(record.ApprovalId, Is.EqualTo(created.ApprovalId));
    }

    [Test]
    public async Task Authenticated_status_remains_available_after_terminal_success()
    {
        using var temp = new TempDirectory();
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"));
        var created = await store.CreateAsync("analysis", JsonDocument.Parse("{}").RootElement.Clone(),
            TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis", CancellationToken.None);
        await store.CompleteAsync(created.ApprovalId, ApprovalState.Succeeded, "verified", CancellationToken.None);

        var status = await store.AuthenticateForStatusAsync(created.ApprovalId, created.Token, CancellationToken.None);

        Assert.That(status.State, Is.EqualTo(ApprovalState.Succeeded));
        Assert.ThrowsAsync<ApprovalAuthenticationException>(() =>
            store.AuthenticateForStatusAsync(created.ApprovalId, "wrong", CancellationToken.None));
    }

    [Test]
    public async Task Indeterminate_execution_rejects_reconciliation_without_exact_file_evidence()
    {
        using var temp = new TempDirectory();
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"));
        var created = await store.CreateAsync("analysis", JsonDocument.Parse("{}").RootElement.Clone(),
            TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis", CancellationToken.None);
        await store.CompleteAsync(created.ApprovalId, ApprovalState.Indeterminate, "response lost", CancellationToken.None);

        var record = await store.AuthenticateForReconciliationAsync(
            created.ApprovalId, created.Token, CancellationToken.None);
        Assert.ThrowsAsync<ArgumentException>(() =>
            store.CompleteVerifiedReconciliationAsync(
                created.ApprovalId, "verified", Array.Empty<ReconciledImportFile>(), CancellationToken.None));
        var completed = await store.GetAsync(created.ApprovalId, CancellationToken.None);

        Assert.That(record.State, Is.EqualTo(ApprovalState.Indeterminate));
        Assert.That(completed!.State, Is.EqualTo(ApprovalState.Indeterminate));
    }

    [Test]
    public async Task Records_command_receipt_exactly_once_after_authorizations()
    {
        using var temp = new TempDirectory();
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"));
        var created = await store.CreateAsync("analysis", JsonSerializer.SerializeToElement(new { value = 1 }),
            TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis", CancellationToken.None);
        await store.RecordAuthorizationBindingsAsync(created.ApprovalId, [Binding("auth-1", "source-1", 1)], CancellationToken.None);

        await store.RecordCommandAsync(created.ApprovalId, 42, "queued", CancellationToken.None);
        var record = await store.GetAsync(created.ApprovalId, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(record!.CommandId, Is.EqualTo(42));
            Assert.That(record.CommandStatus, Is.EqualTo("queued"));
            Assert.That(record.State, Is.EqualTo(ApprovalState.Executing));
        });
        Assert.ThrowsAsync<ApprovalReplayException>(() =>
            store.RecordCommandAsync(created.ApprovalId, 43, "queued", CancellationToken.None));
    }

    [Test]
    public async Task Persists_approval_and_allows_exactly_one_execution_start()
    {
        using var temp = new TempDirectory();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse("2026-10-27T08:00:00Z"));
        var path = Path.Combine(temp.Path, "approvals.json");
        var created = await new ApprovalStore(path, clock).CreateAsync(
            "analysis-1", JsonDocument.Parse("{\"releaseId\":101}").RootElement.Clone(), TimeSpan.FromMinutes(15), CancellationToken.None);

        var reloaded = new ApprovalStore(path, clock);
        var begun = await reloaded.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(begun.State, Is.EqualTo(ApprovalState.Executing));
            Assert.That(begun.Payload.GetProperty("releaseId").GetInt32(), Is.EqualTo(101));
            if (!OperatingSystem.IsWindows())
                Assert.That(File.GetUnixFileMode(path), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        });
        Assert.ThrowsAsync<ApprovalReplayException>(() =>
            reloaded.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None));
    }

    [Test]
    public async Task Wrong_token_and_stale_analysis_fail_without_consuming_approval()
    {
        using var temp = new TempDirectory();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse("2026-10-27T08:00:00Z"));
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"), clock);
        var created = await store.CreateAsync(
            "analysis-1", JsonDocument.Parse("{}").RootElement.Clone(), TimeSpan.FromMinutes(15), CancellationToken.None);

        Assert.ThrowsAsync<ApprovalAuthenticationException>(() =>
            store.BeginExecutionAsync(created.ApprovalId, "wrong", "analysis-1", CancellationToken.None));
        Assert.ThrowsAsync<StaleApprovalException>(() =>
            store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-2", CancellationToken.None));

        var begun = await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None);
        Assert.That(begun.State, Is.EqualTo(ApprovalState.Executing));
    }

    [Test]
    public async Task Expired_approval_fails_closed()
    {
        using var temp = new TempDirectory();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse("2026-10-27T08:00:00Z"));
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"), clock);
        var created = await store.CreateAsync(
            "analysis-1", JsonDocument.Parse("{}").RootElement.Clone(), TimeSpan.FromMinutes(1), CancellationToken.None);
        clock.UtcNow = clock.UtcNow.AddMinutes(2);

        Assert.ThrowsAsync<ApprovalExpiredException>(() =>
            store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None));
    }

    [Test]
    public async Task Completion_is_durable_and_cannot_be_rewritten()
    {
        using var temp = new TempDirectory();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse("2026-10-27T08:00:00Z"));
        var path = Path.Combine(temp.Path, "approvals.json");
        var store = new ApprovalStore(path, clock);
        var created = await store.CreateAsync(
            "analysis-1", JsonDocument.Parse("{}").RootElement.Clone(), TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None);
        await store.CompleteAsync(created.ApprovalId, ApprovalState.Succeeded, "verified", CancellationToken.None);

        var record = await new ApprovalStore(path, clock).GetAsync(created.ApprovalId, CancellationToken.None);
        Assert.That(record!.State, Is.EqualTo(ApprovalState.Succeeded));
        Assert.ThrowsAsync<ApprovalReplayException>(() =>
            store.CompleteAsync(created.ApprovalId, ApprovalState.Failed, "rewrite", CancellationToken.None));
    }

    [Test]
    public async Task Startup_recovery_marks_orphaned_execution_indeterminate_without_retrying()
    {
        using var temp = new TempDirectory();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse("2026-10-27T08:00:00Z"));
        var path = Path.Combine(temp.Path, "approvals.json");
        var store = new ApprovalStore(path, clock);
        var created = await store.CreateAsync(
            "analysis-1", JsonDocument.Parse("{}").RootElement.Clone(), TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None);

        var recovered = await new ApprovalStore(path, clock).RecoverInterruptedExecutionsAsync(CancellationToken.None);
        var record = await store.GetAsync(created.ApprovalId, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(recovered, Is.EqualTo(1));
            Assert.That(record!.State, Is.EqualTo(ApprovalState.Indeterminate));
            Assert.That(record.Outcome, Does.Contain("restart"));
        });
    }

    [Test]
    public async Task Persists_native_authorization_ids_before_command_submission()
    {
        using var temp = new TempDirectory();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse("2026-10-27T08:00:00Z"));
        var path = Path.Combine(temp.Path, "approvals.json");
        var store = new ApprovalStore(path, clock);
        var created = await store.CreateAsync(
            "analysis-1", JsonDocument.Parse("{}").RootElement.Clone(), TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None);

        await store.RecordAuthorizationBindingsAsync(created.ApprovalId,
            [Binding("abc", "source-1", 1), Binding("def", "source-2", 2)], CancellationToken.None);
        var record = await new ApprovalStore(path, clock).GetAsync(created.ApprovalId, CancellationToken.None);

        Assert.That(record!.AuthorizationIds, Is.EqualTo(new[] { "abc", "def" }));
        Assert.That(record.AuthorizationBindings!.Select(binding => binding.SourceId),
            Is.EqualTo(new[] { "source-1", "source-2" }));
        Assert.ThrowsAsync<ApprovalReplayException>(() =>
            store.RecordAuthorizationBindingsAsync(created.ApprovalId,
                [Binding("replacement", "source-3", 3)], CancellationToken.None));
    }

    [Test]
    public async Task Authentication_reads_payload_without_consuming_approval()
    {
        using var temp = new TempDirectory();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse("2026-10-27T08:00:00Z"));
        var store = new ApprovalStore(Path.Combine(temp.Path, "approvals.json"), clock);
        var created = await store.CreateAsync(
            "analysis-1", JsonDocument.Parse("{\"value\":7}").RootElement.Clone(), TimeSpan.FromMinutes(15), CancellationToken.None);

        var authenticated = await store.AuthenticateAsync(created.ApprovalId, created.Token, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(authenticated.State, Is.EqualTo(ApprovalState.Approved));
            Assert.That(authenticated.Payload.GetProperty("value").GetInt32(), Is.EqualTo(7));
        });
        Assert.ThrowsAsync<ApprovalAuthenticationException>(() =>
            store.AuthenticateAsync(created.ApprovalId, "wrong", CancellationToken.None));
        var begun = await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis-1", CancellationToken.None);
        Assert.That(begun.State, Is.EqualTo(ApprovalState.Executing));
    }

    private static ApprovalAuthorizationBinding Binding(string authorizationId, string sourceId, int trackId) =>
        new(authorizationId, sourceId, trackId, $"/downloads/{sourceId}.flac", 1, (ulong)trackId);

    private static async Task<(CreatedApproval Created, ReconciledImportFile Evidence)> CreateReconciledImportAsync(
        ApprovalStore store,
        string downloadId)
    {
        var quality = new JsonObject { ["quality"] = new JsonObject { ["id"] = 1 } };
        var identity = new FileIdentity(1, 2, 123, 1, 0, 1, 0, 0x1A4, 1000, 1000, 2);
        var plan = new ApprovedImportPlan(
            "analysis", downloadId, 5, 10, 101, "safety",
            [new ApprovedImportFile("source-1", 77, "/downloads/track.flac", 1001,
                quality, 0, downloadId, 123, identity)], "/library");
        var created = await store.CreateAsync("analysis", JsonSerializer.SerializeToElement(plan),
            TimeSpan.FromMinutes(15), CancellationToken.None);
        await store.BeginExecutionAsync(created.ApprovalId, created.Token, "analysis", CancellationToken.None);
        await store.RecordAuthorizationBindingsAsync(created.ApprovalId,
            [new ApprovalAuthorizationBinding("auth-1", "source-1", 1001, "/downloads/track.flac", 1, 2)],
            CancellationToken.None);
        var evidence = new ReconciledImportFile(
            30, "auth-1", "source-1", 40, 1001, "/downloads/track.flac", 1, 2,
            "/library/track.flac", 123, quality, 0, 1, 2);
        await store.CompleteVerifiedReconciliationAsync(created.ApprovalId, "verified", [evidence], CancellationToken.None);
        return (created, evidence);
    }

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = value;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ai-import-approval-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
