using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using XHealth.Application.Abstractions;
using XHealth.Application.Ingest;
using XHealth.Application.Metrics;
using XHealth.Application.Monitoring;
using XHealth.Application.Notifications;
using XHealth.Application.Options;
using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;
using Xunit;

namespace XHealth.Application.Tests;

public sealed class ApplicationFlowTests
{
    private static readonly DateTimeOffset CurrentTime =
        new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Ingest_DuplicateSamplesAreNotEvaluatedTwice()
    {
        var fixture = new Fixture();
        fixture.Store.GlobalRules.Add(Rule(MetricKind.Cpu, 85, consecutiveSamples: 1));
        var batch = Command(fixture.Store.Host.Id, SampleAt(fixture.Time.GetUtcNow(), cpu: 90));

        var first = Assert.IsType<IngestOutcome.Processed>(await fixture.Ingest.HandleAsync(batch));
        var replay = Assert.IsType<IngestOutcome.Processed>(await fixture.Ingest.HandleAsync(batch));

        Assert.Equal(1, first.Accepted);
        Assert.Equal(0, first.Duplicates);
        Assert.Equal(0, replay.Accepted);
        Assert.Equal(1, replay.Duplicates);
        Assert.Single(fixture.Store.Alerts);
        Assert.Single(fixture.Publisher.Opened);
    }

    [Fact]
    public async Task Ingest_DropsInvalidSamplesAndProcessesValidOnes()
    {
        var fixture = new Fixture();
        var valid = SampleAt(fixture.Time.GetUtcNow(), cpu: 20);
        var invalid = SampleAt(fixture.Time.GetUtcNow().AddSeconds(1), cpu: 20) with { RamPct = 101 };

        var outcome = Assert.IsType<IngestOutcome.Processed>(
            await fixture.Ingest.HandleAsync(Command(fixture.Store.Host.Id, valid, invalid)));

        Assert.Equal(1, outcome.Accepted);
        Assert.Equal(1, outcome.Rejected);
        Assert.Empty(fixture.Store.Alerts);
    }

    [Fact]
    public async Task Ingest_SuppressesBackfilledAlertNotification()
    {
        var fixture = new Fixture();
        fixture.Store.GlobalRules.Add(Rule(MetricKind.Cpu, 85, consecutiveSamples: 1));
        var sample = SampleAt(fixture.Time.GetUtcNow().AddMinutes(-20), cpu: 90);

        await fixture.Ingest.HandleAsync(Command(fixture.Store.Host.Id, sample));

        var alert = Assert.Single(fixture.Store.Alerts);
        Assert.True(alert.BackFilled);
        Assert.Equal(NotifyStatus.Supressed, alert.OpenNotify);
        Assert.Empty(fixture.Publisher.Opened);
    }

    [Fact]
    public async Task Ingest_SuppressesReopenDuringNotificationCooldown()
    {
        var fixture = new Fixture();
        fixture.Store.GlobalRules.Add(Rule(MetricKind.Cpu, 85, consecutiveSamples: 1));
        var now = fixture.Time.GetUtcNow();
        await fixture.Ingest.HandleAsync(Command(fixture.Store.Host.Id,
            SampleAt(now.AddMinutes(-3), cpu: 90),
            SampleAt(now.AddMinutes(-2), cpu: 70),
            SampleAt(now.AddMinutes(-1), cpu: 90)));

        Assert.Equal(2, fixture.Store.Alerts.Count);
        Assert.Equal(NotifyStatus.Pending, fixture.Store.Alerts[0].OpenNotify);
        Assert.Equal(NotifyStatus.Supressed, fixture.Store.Alerts[1].OpenNotify);
        Assert.Equal(2, fixture.Publisher.Opened.Count);
    }

    [Fact]
    public async Task HostDown_IsOpenedAndClosedWhenIngestRecovers()
    {
        var fixture = new Fixture();
        fixture.Store.GlobalRules.Add(Rule(MetricKind.HostDown, 120, consecutiveSamples: 1));
        fixture.Store.Status = new HostStatus(
            fixture.Store.Host.Id,
            fixture.Time.GetUtcNow().AddMinutes(-5),
            fixture.Time.GetUtcNow().AddMinutes(-5),
            10,
            20,
            Array.Empty<DiskSample>(),
            null);
        var hostDown = new CheckHostsDownHandler(
            fixture.Store,
            fixture.Store,
            fixture.Store,
            fixture.Store,
            fixture.Publisher,
            fixture.Time,
            Microsoft.Extensions.Options.Options.Create(new AlertingOptions()),
            NullLogger<CheckHostsDownHandler>.Instance);

        await hostDown.HandleAsync();
        Assert.Equal(AlertStatus.Firing, fixture.Store.States[(MetricKind.HostDown, string.Empty)].Status);
        Assert.Single(fixture.Publisher.Offline);

        await fixture.Ingest.HandleAsync(Command(
            fixture.Store.Host.Id, SampleAt(fixture.Time.GetUtcNow(), cpu: 10)));

        Assert.Equal(AlertStatus.Ok, fixture.Store.States[(MetricKind.HostDown, string.Empty)].Status);
        Assert.NotNull(fixture.Store.Alerts.Single().ResolvedAt);
        Assert.Single(fixture.Publisher.Online);
    }

    [Fact]
    public async Task NotificationDispatch_RetriesAndMarksFailureAtLimit()
    {
        var fixture = new Fixture();
        fixture.Store.PendingNotifications.Add(new PendingNotification(
            new NotificationPayload(
                1, fixture.Store.Host.Id, fixture.Store.Host.Name, MetricKind.Cpu, string.Empty,
                fixture.Time.GetUtcNow(), null, 85, 90),
            NotifyStatus.Pending,
            NotifyStatus.None,
            0));
        fixture.Store.Channels.Add(new NotificationChannel(1, "test", "test", "{}", true, fixture.Time.GetUtcNow()));
        var dispatcher = new DispatchPendingNotificationsHandler(
            fixture.Store,
            fixture.Store,
            [new FailingNotificationChannel()],
            Microsoft.Extensions.Options.Options.Create(new AlertingOptions { NotificationMaxAttempts = 2 }),
            NullLogger<DispatchPendingNotificationsHandler>.Instance);

        await dispatcher.HandleAsync();
        await dispatcher.HandleAsync();

        Assert.Equal(2, fixture.Store.FailureAttempts);
        Assert.True(fixture.Store.NotificationFailed);
    }

    [Fact]
    public async Task NotificationDispatch_LeavesPendingWhenNoChannelMatches()
    {
        var fixture = new Fixture();
        var pending = new PendingNotification(
            new NotificationPayload(
                1, fixture.Store.Host.Id, fixture.Store.Host.Name, MetricKind.Cpu, string.Empty,
                fixture.Time.GetUtcNow(), null, 85, 90),
            NotifyStatus.Pending,
            NotifyStatus.None,
            0);
        fixture.Store.PendingNotifications.Add(pending);
        var dispatcher = new DispatchPendingNotificationsHandler(
            fixture.Store,
            fixture.Store,
            [],
            Microsoft.Extensions.Options.Options.Create(new AlertingOptions()),
            NullLogger<DispatchPendingNotificationsHandler>.Instance);

        await dispatcher.HandleAsync();

        Assert.Contains(pending, fixture.Store.PendingNotifications);
    }

    [Fact]
    public async Task NotificationDispatch_SendsOpenedAndResolvedEventsSeparately()
    {
        var fixture = new Fixture();
        fixture.Store.PendingNotifications.Add(new PendingNotification(
            new NotificationPayload(
                1, fixture.Store.Host.Id, fixture.Store.Host.Name, MetricKind.Cpu, string.Empty,
                fixture.Time.GetUtcNow(), fixture.Time.GetUtcNow().AddMinutes(1), 85, 90),
            NotifyStatus.Pending,
            NotifyStatus.Pending,
            0));
        fixture.Store.Channels.Add(new NotificationChannel(1, "test", "test", "{}", true, fixture.Time.GetUtcNow()));
        var channel = new RecordingNotificationChannel();
        var dispatcher = new DispatchPendingNotificationsHandler(
            fixture.Store,
            fixture.Store,
            [channel],
            Microsoft.Extensions.Options.Options.Create(new AlertingOptions()),
            NullLogger<DispatchPendingNotificationsHandler>.Instance);

        await dispatcher.HandleAsync();

        Assert.Equal(
            [NotificationEventKind.Opened, NotificationEventKind.Resolved],
            channel.Events);
        Assert.Empty(fixture.Store.PendingNotifications);
    }

    [Theory]
    [InlineData(1, 0, 30)]
    [InlineData(6, 1, 0)]
    [InlineData(24, 5, 0)]
    [InlineData(168, 30, 0)]
    [InlineData(169, 120, 0)]
    public void PickBucket_SelectsBucketForRange(int hours, int expectedMinutes, int expectedSeconds)
    {
        var bucket = GetMetricsQuery.PickBucket(TimeSpan.FromHours(hours));

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes) + TimeSpan.FromSeconds(expectedSeconds), bucket);
    }

    private static IngestSamplesCommand Command(Guid hostId, params IngestSample[] samples) =>
        new(hostId, samples);

    private static IngestSample SampleAt(DateTimeOffset ts, double? cpu) =>
        new("agent-1", ts, cpu, 40, 1000, 1000, Array.Empty<IngestDisk>(),
            Array.Empty<ProcessInfo>(), Array.Empty<ProcessInfo>(), null);

    private static AlertRule Rule(MetricKind metric, int threshold, int consecutiveSamples) =>
        new(1, null, metric, threshold, consecutiveSamples, 5, 1800, true);

    private sealed class Fixture
    {
        public Fixture()
        {
            Time = new FakeTimeProvider(CurrentTime);
            Store = new InMemoryStore(Time.GetUtcNow());
            Publisher = new InMemoryPublisher();
            Ingest = new IngestSamplesHandler(
                Store,
                Store,
                Store,
                Store,
                Store,
                Store,
                Publisher,
                Time,
                Microsoft.Extensions.Options.Options.Create(new IngestOptions()),
                Microsoft.Extensions.Options.Options.Create(new RetentionOptions()),
                NullLogger<IngestSamplesHandler>.Instance);
        }

        public FakeTimeProvider Time { get; }
        public InMemoryStore Store { get; }
        public InMemoryPublisher Publisher { get; }
        public IngestSamplesHandler Ingest { get; }
    }

    private sealed class InMemoryPublisher : IRealtimePublisher
    {
        public List<Alert> Opened { get; } = [];
        public List<Alert> Resolved { get; } = [];
        public List<Guid> Offline { get; } = [];
        public List<Guid> Online { get; } = [];

        public Task PublishSampleAsync(Guid hostId, HostStatus status, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PublishAlertOpenedAsync(Alert alert, CancellationToken cancellationToken)
        {
            Opened.Add(alert);
            return Task.CompletedTask;
        }
        public Task PublishAlertResolvedAsync(Alert alert, CancellationToken cancellationToken)
        {
            Resolved.Add(alert);
            return Task.CompletedTask;
        }
        public Task PublishHostOfflineAsync(Guid hostId, CancellationToken cancellationToken)
        {
            Offline.Add(hostId);
            return Task.CompletedTask;
        }
        public Task PublishHostOnlineAsync(Guid hostId, CancellationToken cancellationToken)
        {
            Online.Add(hostId);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingNotificationChannel : INotificationChannel
    {
        public string Kind => "test";

        public Task SendAsync(
            NotificationChannel channel,
            NotificationPayload payload,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Expected test delivery failure.");
    }

    private sealed class RecordingNotificationChannel : INotificationChannel
    {
        public string Kind => "test";
        public List<NotificationEventKind> Events { get; } = [];

        public Task SendAsync(
            NotificationChannel channel,
            NotificationPayload payload,
            CancellationToken cancellationToken)
        {
            Events.Add(payload.EventKind);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryStore(DateTimeOffset createdAt) :
        IUnitOfWork,
        IHostRepository,
        ISampleStore,
        IHostStatusStore,
        IAlertRuleStore,
        IAlertStateStore,
        IMetricsReader,
        INotificationOutbox,
        INotificationChannelStore,
        IPartitionMaintainer
    {
        private readonly HashSet<DateTimeOffset> _sampleTimestamps = [];
        private long _nextAlertId;

        public Host Host { get; } = new(
            Guid.NewGuid(), "test-host", "agent-1", "prefix", [], true, createdAt);
        public HostStatus? Status { get; set; }
        public Dictionary<(MetricKind Metric, string Subject), AlertState> States { get; } = [];
        public List<AlertRule> GlobalRules { get; } = [];
        public List<AlertRule> HostRules { get; } = [];
        public List<Alert> Alerts { get; } = [];
        public List<NotificationChannel> Channels { get; } = [];
        public List<PendingNotification> PendingNotifications { get; } = [];
        public int FailureAttempts { get; private set; }
        public bool NotificationFailed { get; private set; }

        public Task BeginTransactionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AcquireHostLockAsync(Guid hostId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> TryAcquireWorkerLockAsync(long key, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<Host?> FindByKeyPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            Task.FromResult<Host?>(Host.ApiKeyPrefix == prefix ? Host : null);
        public Task<Host?> FindByIdAsync(Guid hostId, CancellationToken cancellationToken) =>
            Task.FromResult<Host?>(Host.Id == hostId ? Host : null);
        public Task<IReadOnlyList<Host>> GetEnabledAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Host>>([Host]);
        public Task CreateAsync(Host host, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BindAgentIdAsync(Guid hostId, string agentId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<HostStatic?> GetStaticAsync(Guid hostId, CancellationToken cancellationToken) =>
            Task.FromResult<HostStatic?>(null);
        public Task UpsertStaticAsync(HostStatic hostStatic, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlySet<DateTimeOffset>> InsertSamplesAsync(
            Guid hostId,
            IReadOnlyList<Sample> samples,
            CancellationToken cancellationToken)
        {
            var inserted = samples.Select(sample => sample.Ts).Where(_sampleTimestamps.Add).ToHashSet();
            return Task.FromResult<IReadOnlySet<DateTimeOffset>>(inserted);
        }
        public Task InsertDiskSamplesAsync(Guid hostId, IReadOnlyList<DiskSample> samples, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task InsertProcessSnapshotsAsync(Guid hostId, IReadOnlyList<ProcessSnapshot> snapshots, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task UpsertMonotonicAsync(HostStatus status, CancellationToken cancellationToken)
        {
            Status = status;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<HostOverviewItem>> GetOverviewAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<HostOverviewItem>>([]);
        public Task<HostStatus?> GetByHostIdAsync(Guid hostId, CancellationToken cancellationToken) =>
            Task.FromResult(Status);
        public Task<IReadOnlyList<EnabledHostStatus>> GetEnabledHostsWithStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<EnabledHostStatus>>(
                Host.Enabled && Status is not null ? [new EnabledHostStatus(Host, Status)] : []);

        public Task<IReadOnlyList<AlertRule>> GetGlobalRulesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AlertRule>>(GlobalRules);
        public Task<IReadOnlyList<AlertRule>> GetRulesForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AlertRule>>(HostRules);
        public Task<IReadOnlyList<AlertRule>> GetAllRulesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AlertRule>>(GlobalRules.Concat(HostRules).ToArray());
        public Task<AlertRule> UpsertRuleAsync(AlertRuleWrite rule, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<AlertState>> GetStatesForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AlertState>>(States.Values.ToArray());
        public Task<AlertState?> GetStateAsync(
            Guid hostId, MetricKind metric, string subject, CancellationToken cancellationToken) =>
            Task.FromResult(States.GetValueOrDefault((metric, subject)));
        public Task UpsertStateAsync(AlertState state, CancellationToken cancellationToken)
        {
            States[(state.Metric, state.Subject)] = state;
            return Task.CompletedTask;
        }
        public Task<Alert> OpenAlertAsync(Alert alert, CancellationToken cancellationToken)
        {
            var created = alert with { Id = ++_nextAlertId };
            Alerts.Add(created);
            return Task.FromResult(created);
        }
        public Task UpdatePeakValueAsync(long alertId, double value, CancellationToken cancellationToken)
        {
            var index = Alerts.FindIndex(alert => alert.Id == alertId);
            Alerts[index] = Alerts[index] with { PeakValue = Math.Max(Alerts[index].PeakValue, value) };
            return Task.CompletedTask;
        }
        public Task CloseAlertAsync(
            long alertId, DateTimeOffset resolvedAt, bool suppressResolveNotification, CancellationToken cancellationToken)
        {
            var index = Alerts.FindIndex(alert => alert.Id == alertId);
            var alert = Alerts[index];
            Alerts[index] = alert with
            {
                ResolvedAt = resolvedAt,
                ResolveNotify = suppressResolveNotification
                    || alert.OpenNotify is NotifyStatus.Supressed or NotifyStatus.None
                    ? NotifyStatus.Supressed
                    : NotifyStatus.Pending
            };
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<Alert>> GetAlertsAsync(AlertQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Alert>>(Alerts
                .Where(alert => query.HostId is null || query.HostId == alert.HostId)
                .Where(alert => query.State is null
                    || (query.State == AlertStatus.Firing) == (alert.ResolvedAt is null))
                .ToArray());
        public Task<int> CleanupStaleMountStatesAsync(int staleDays, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<MetricSeriesPoint>> GetSeriesAsync(
            Guid hostId, DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MetricSeriesPoint>>([]);
        public Task<IReadOnlyList<DiskSeriesPoint>> GetDiskSeriesAsync(
            Guid hostId, DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DiskSeriesPoint>>([]);
        public Task<ProcessSnapshot?> GetNearestProcessSnapshotAsync(
            Guid hostId, DateTimeOffset? at, CancellationToken cancellationToken) =>
            Task.FromResult<ProcessSnapshot?>(null);

        public Task<IReadOnlyList<PendingNotification>> ClaimPendingAsync(
            int batchSize, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PendingNotification>>(
                NotificationFailed
                    ? []
                    : PendingNotifications
                        .Where(notification => notification.OpenNotify == NotifyStatus.Pending
                            || notification.ResolveNotify == NotifyStatus.Pending)
                        .Take(batchSize)
                        .ToArray());
        public Task<IReadOnlyList<NotificationChannel>> GetEnabledChannelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<NotificationChannel>>(Channels.Where(channel => channel.Enabled).ToArray());
        public Task MarkSentAsync(
            PendingNotification notification,
            NotificationEventKind eventKind,
            CancellationToken cancellationToken)
        {
            var index = PendingNotifications.FindIndex(
                item => item.Payload.AlertId == notification.Payload.AlertId);
            var current = PendingNotifications[index];
            var updated = current with
            {
                OpenNotify = eventKind == NotificationEventKind.Opened
                    ? NotifyStatus.Sent
                    : current.OpenNotify,
                ResolveNotify = eventKind == NotificationEventKind.Resolved
                    ? NotifyStatus.Sent
                    : current.ResolveNotify
            };
            if (updated.OpenNotify != NotifyStatus.Pending && updated.ResolveNotify != NotifyStatus.Pending)
            {
                PendingNotifications.RemoveAt(index);
            }
            else
            {
                PendingNotifications[index] = updated;
            }
            return Task.CompletedTask;
        }
        public Task RecordFailureAsync(
            PendingNotification notification,
            NotificationEventKind eventKind,
            int maxAttempts,
            CancellationToken cancellationToken)
        {
            FailureAttempts++;
            NotificationFailed = FailureAttempts >= maxAttempts;
            if (NotificationFailed)
            {
                var index = PendingNotifications.FindIndex(
                    item => item.Payload.AlertId == notification.Payload.AlertId);
                var current = PendingNotifications[index];
                PendingNotifications[index] = current with
                {
                    OpenNotify = eventKind == NotificationEventKind.Opened
                        ? NotifyStatus.Failed
                        : current.OpenNotify,
                    ResolveNotify = eventKind == NotificationEventKind.Resolved
                        ? NotifyStatus.Failed
                        : current.ResolveNotify
                };
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NotificationChannel>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<NotificationChannel>>(Channels);
        public Task<NotificationChannel?> GetByIdAsync(long id, CancellationToken cancellationToken) =>
            Task.FromResult(Channels.FirstOrDefault(channel => channel.Id == id));
        public Task<NotificationChannel> CreateAsync(
            NotificationChannelWrite channel, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<NotificationChannel?> UpdateAsync(
            long id, NotificationChannelWrite channel, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<bool> DeleteAsync(long id, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<int> EnsurePartitionsAsync(
            string tableName, DateOnly fromDate, int days, CancellationToken cancellationToken) =>
            Task.FromResult(0);
        public Task<int> DropOldPartitionsAsync(
            string tableName, int keepDays, CancellationToken cancellationToken) =>
            Task.FromResult(0);
        public Task<long> CountDefaultPartitionRowsAsync(string tableName, CancellationToken cancellationToken) =>
            Task.FromResult(0L);
    }
}
