using System.Collections.Concurrent;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Sync;
using DocumentControl.Tests.Harness;
using DocumentControl.Web.Hubs;
using DocumentControl.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public sealed class NodeSyncAndBackgroundResyncTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;

    public NodeSyncAndBackgroundResyncTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new AppDbContext(options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task NodeSyncService_KeysetBatching_And_SupersededById_AcrossMultiplePackages()
    {
        // Arrange: 3 packages, 1150 syncable versions + 2 non-syncable versions (Draft / Error)
        var pkgA = new DocumentPackage("Pkg-A", @"C:\Docs\Pkg-A");
        var pkgB = new DocumentPackage("Pkg-B", @"C:\Docs\Pkg-B");
        var pkgC = new DocumentPackage("Pkg-C", @"C:\Docs\Pkg-C");
        _db.Packages.AddRange(pkgA, pkgB, pkgC);
        await _db.SaveChangesAsync();

        // Pkg-A: v1 (Obsolete), v2 (Canceled), v3 (Actual)
        var a1 = pkgA.CreateNewVersion("a1.pdf", false);
        await _db.SaveChangesAsync();
        pkgA.PromoteVersionToActual(a1.Id);

        var a2 = pkgA.CreateNewVersion("a2.pdf", false);
        await _db.SaveChangesAsync();
        pkgA.PromoteVersionToActual(a2.Id); // marks a1 Obsolete

        var a3 = pkgA.CreateNewVersion("a3.pdf", false);
        await _db.SaveChangesAsync();
        pkgA.CancelVersion(a2.Id);          // marks a2 Canceled
        pkgA.PromoteVersionToActual(a3.Id); // a3 Actual

        // Plus a Processing (non-syncable) version that must NOT be synced
        pkgA.CreateNewVersion("a_draft.pdf", false);

        // Pkg-B: v1 (Obsolete) created early (in batch 1), then 1145 versions in Pkg-C (spanning batches 1..3),
        // then v2 (Actual) in Pkg-B (in batch 3) so SupersededById must resolve across batches!
        var b1 = pkgB.CreateNewVersion("b1.pdf", false);
        await _db.SaveChangesAsync();
        pkgB.PromoteVersionToActual(b1.Id);

        var pkgCVersions = new List<DocumentVersion>(1145);
        for (int i = 1; i <= 1145; i++)
        {
            pkgCVersions.Add(pkgC.CreateNewVersion($"c_{i}.pdf", false));
        }
        await _db.SaveChangesAsync();
        foreach (var cv in pkgCVersions)
        {
            pkgC.PromoteVersionToActual(cv.Id);
        }

        var b2 = pkgB.CreateNewVersion("b2.pdf", false);
        await _db.SaveChangesAsync();
        pkgB.PromoteVersionToActual(b2.Id); // marks b1 Obsolete, b2 Actual

        await _db.SaveChangesAsync();

        var syncClient = new RecordingSyncClient();
        var nodesOptions = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            ResyncBatchDelayMs = 0,
            VerifierNodes =
            [
                new VerifierNodeConfig
                {
                    Id = "node-1",
                    Name = "Node 1",
                    BaseUrl = "http://127.0.0.1:5100",
                    RouteToken = "tok-1",
                    IsEnabled = true
                }
            ]
        });

        var svc = new NodeSyncService(_db, syncClient, nodesOptions, NullLogger<NodeSyncService>.Instance);
        var progressReports = new List<ResyncProgressInfo>();
        var progress = new SyncProgressCollector(progressReports);

        // Act
        int totalPushed = await svc.FullResyncAsync("node-1", progress, CancellationToken.None);

        // Assert
        Assert.Equal(1150, totalPushed);
        Assert.Equal([500, 500, 150], syncClient.Batches.Select(b => b.Count).ToArray());

        var allSent = syncClient.Batches.SelectMany(b => b).ToDictionary(x => x.Id);
        Assert.Equal(1150, allSent.Count);

        // Non-syncable Draft version must not be sent
        Assert.DoesNotContain(allSent.Values, x => x.RawSourceName == "a_draft.pdf");

        // SupersededById within Pkg-A
        Assert.Equal(a2.Id, allSent[a1.Id].SupersededById);
        Assert.Equal(a3.Id, allSent[a2.Id].SupersededById);
        Assert.Null(allSent[a3.Id].SupersededById);

        // Cross-batch SupersededById within Pkg-B (b1 in batch 1 -> b2 in batch 3)
        Assert.Equal(b2.Id, allSent[b1.Id].SupersededById);
        Assert.Null(allSent[b2.Id].SupersededById);

        // Progress callbacks: initial (0, 1150) + 3 batches
        Assert.Equal(4, progressReports.Count);
        Assert.Equal(new ResyncProgressInfo(0, 1150), progressReports[0]);
        Assert.Equal(new ResyncProgressInfo(500, 1150), progressReports[1]);
        Assert.Equal(new ResyncProgressInfo(1000, 1150), progressReports[2]);
        Assert.Equal(new ResyncProgressInfo(1150, 1150), progressReports[3]);
    }

    [Fact]
    public async Task BackgroundResyncService_CompletesInBackground_UpdatesProgressAndPreventsDuplicates()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeSyncService = new ControlledNodeSyncService(gate);
        var hubContext = new RecordingHubContext();
        var auditService = new RecordingAuditService();

        var services = new ServiceCollection();
        services.AddScoped<INodeSyncService>(_ => fakeSyncService);
        using var provider = services.BuildServiceProvider();

        using var bgService = new BackgroundResyncService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            hubContext,
            NullLogger<BackgroundResyncService>.Instance,
            auditService);

        // Act 1: Start resync and verify duplicate start is rejected
        var firstStart = bgService.StartResync("node-1", "admin", "Administrator", "127.0.0.1");
        Assert.True(firstStart.Started);

        await fakeSyncService.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var duplicateStart = bgService.StartResync("node-1", "admin", "Administrator", "127.0.0.1");
        Assert.False(duplicateStart.Started);
        Assert.Contains("уже выполняется", duplicateStart.Message);

        var midStatus = bgService.GetStatus("node-1");
        Assert.NotNull(midStatus);
        Assert.True(midStatus!.IsRunning);

        // Act 2: Unblock background resync and wait for completion
        gate.SetResult();

        ResyncNodeStatus? finalStatus = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            finalStatus = bgService.GetStatus("node-1");
            if (finalStatus is { IsRunning: false, IsCompleted: true })
                break;
            await Task.Delay(20);
        }

        // Assert
        Assert.NotNull(finalStatus);
        Assert.False(finalStatus!.IsRunning);
        Assert.True(finalStatus.IsCompleted);
        Assert.Equal(100.0, finalStatus.Percent);
        Assert.Equal(100, finalStatus.ProcessedCount);
        Assert.Equal(100, finalStatus.TotalCount);
        Assert.Null(finalStatus.LastError);

        // SignalR "resyncProgress" broadcast at start and completion
        Assert.Contains(hubContext.SentEvents, e => e.Method == "resyncProgress" && e.Status.IsCompleted);

        // Audit entry written on completion
        var audit = Assert.Single(auditService.Events);
        Assert.Equal("FullResyncNode", audit.Action);
        Assert.Equal("node-1", audit.Target);
        Assert.True(audit.Success);
    }

    private sealed class SyncProgressCollector : IProgress<ResyncProgressInfo>
    {
        private readonly List<ResyncProgressInfo> _reports;
        public SyncProgressCollector(List<ResyncProgressInfo> reports) => _reports = reports;
        public void Report(ResyncProgressInfo value) => _reports.Add(value);
    }

    private sealed class RecordingSyncClient : IVerifierSyncClient
    {
        public List<IReadOnlyList<SyncVersionItem>> Batches { get; } = new();

        public Task<SyncDispatchResult> SendBatchAsync(
            string baseUrl,
            string routeToken,
            IReadOnlyList<SyncVersionItem> items,
            int timeoutSeconds,
            CancellationToken ct)
        {
            Batches.Add(items);
            return Task.FromResult(new SyncDispatchResult(true));
        }

        public Task<bool> CheckHealthAsync(string baseUrl, string healthRouteToken, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult(true);
    }

    private sealed class ControlledNodeSyncService : INodeSyncService
    {
        private readonly TaskCompletionSource _gate;
        public TaskCompletionSource StartedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ControlledNodeSyncService(TaskCompletionSource gate) => _gate = gate;

        public Task<int> FullResyncAsync(string nodeId, CancellationToken ct = default)
            => FullResyncAsync(nodeId, null, ct);

        public async Task<int> FullResyncAsync(string nodeId, IProgress<ResyncProgressInfo>? progress, CancellationToken ct = default)
        {
            progress?.Report(new ResyncProgressInfo(0, 100));
            StartedSignal.TrySetResult();
            await _gate.Task.WaitAsync(ct);
            progress?.Report(new ResyncProgressInfo(50, 100));
            progress?.Report(new ResyncProgressInfo(100, 100));
            return 100;
        }
    }

    private sealed class RecordingHubContext : IHubContext<NotificationHub>
    {
        public ConcurrentQueue<(string Method, ResyncNodeStatus Status)> SentEvents { get; } = new();
        public IHubClients Clients { get; }
        public IGroupManager Groups => throw new NotImplementedException();

        public RecordingHubContext()
        {
            Clients = new RecordingHubClients(SentEvents);
        }

        private sealed class RecordingHubClients : IHubClients
        {
            private readonly IClientProxy _all;
            public RecordingHubClients(ConcurrentQueue<(string Method, ResyncNodeStatus Status)> events)
                => _all = new RecordingClientProxy(events);

            public IClientProxy All => _all;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _all;
            public IClientProxy Client(string connectionId) => _all;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _all;
            public IClientProxy Group(string groupName) => _all;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _all;
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => _all;
            public IClientProxy User(string userId) => _all;
            public IClientProxy Users(IReadOnlyList<string> userIds) => _all;
        }

        private sealed class RecordingClientProxy : IClientProxy
        {
            private readonly ConcurrentQueue<(string Method, ResyncNodeStatus Status)> _events;
            public RecordingClientProxy(ConcurrentQueue<(string Method, ResyncNodeStatus Status)> events) => _events = events;

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                if (args.Length > 0 && args[0] is ResyncNodeStatus status)
                    _events.Enqueue((method, status));
                return Task.CompletedTask;
            }
        }
    }

    private sealed class RecordingAuditService : IUserActionAuditService
    {
        public ConcurrentQueue<UserActionEvent> Events { get; } = new();
        public bool IsEnabled => true;
        public bool LogAdminActions => true;
        public string LogFilePath => string.Empty;
        public string LogDirectory => string.Empty;

        public Task LogAsync(
            string username,
            string role,
            string action,
            string? target = null,
            string? details = null,
            string? ipAddress = null,
            bool success = true,
            CancellationToken ct = default)
        {
            Events.Enqueue(new UserActionEvent(DateTime.UtcNow, username, role, action, target, details, ipAddress, success));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<UserActionEvent>> GetRecentEventsAsync(int limit = 500, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<UserActionEvent>>(Events.ToList());
    }
}
