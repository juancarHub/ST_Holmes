using HddChecker.Core.Acquisition;
using HddChecker.Core.Analysis;
using HddChecker.Core.Longitudinal;
using HddChecker.Core.Smartctl;
using HddChecker.Storage;

namespace HddChecker.Core.Tests;

public sealed class CaptureIndexTests
{
    [Fact]
    public async Task SynchronizationIsIdempotent()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"hdd-checker-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var package = CreatePackage();
            var identity = DeviceIdentity.FromSnapshot(package.Snapshot);
            var entry = new CaptureCatalogEntry(temporaryDirectory, identity, package);
            var catalog = new CaptureCatalog(
                [new DeviceCaptureHistory(identity, [entry])],
                []);
            var index = new CaptureIndex(Path.Combine(temporaryDirectory, "test.db"));

            await index.SynchronizeAsync(catalog);
            await index.SynchronizeAsync(catalog);
            var counts = await index.GetCountsAsync();
            var statuses = await index.GetStatusesAsync("SYNTHETIC");
            var measurements = await index.GetMeasurementsAsync(identity.Key);

            Assert.Equal(1, counts.Devices);
            Assert.Equal(1, counts.Captures);
            var status = Assert.Single(statuses);
            Assert.Equal("SYNTHETIC ATA", status.ModelName);
            Assert.True(status.SmartPassed);
            var measurement = Assert.Single(measurements);
            Assert.Equal("synthetic-capture", measurement.CaptureId);
            Assert.Equal(25, measurement.TemperatureCelsius);
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task WarningIsQueuedOnceAndCanBeMarkedDelivered()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"hdd-checker-alert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var package = CreateWarningPackage();
            var identity = DeviceIdentity.FromSnapshot(package.Snapshot);
            var entry = new CaptureCatalogEntry(temporaryDirectory, identity, package);
            var catalog = new CaptureCatalog(
                [new DeviceCaptureHistory(identity, [entry])],
                []);
            var index = new CaptureIndex(Path.Combine(temporaryDirectory, "test.db"));

            await index.SynchronizeAsync(catalog);
            Assert.Equal(1, await index.QueueLatestNotificationsAsync());
            Assert.Equal(0, await index.QueueLatestNotificationsAsync());
            var notification = Assert.Single(await index.GetPendingNotificationsAsync());
            Assert.Equal(FindingSeverity.Warning, notification.Severity);
            var historyEntry = Assert.Single(await index.GetNotificationHistoryAsync(identity.Key));
            Assert.Equal(notification.EventKey, historyEntry.EventKey);

            await index.MarkNotificationDeliveredAsync(notification.EventKey);

            Assert.Empty(await index.GetPendingNotificationsAsync());
            Assert.Single(await index.GetNotificationHistoryAsync(identity.Key));
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ResetTrackingRemovesDeviceHistoryAndNotifications()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"hdd-checker-reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var package = CreateWarningPackage();
            var identity = DeviceIdentity.FromSnapshot(package.Snapshot);
            var entry = new CaptureCatalogEntry(temporaryDirectory, identity, package);
            var catalog = new CaptureCatalog(
                [new DeviceCaptureHistory(identity, [entry])],
                []);
            var index = new CaptureIndex(Path.Combine(temporaryDirectory, "test.db"));

            await index.SynchronizeAsync(catalog);
            Assert.Equal(1, await index.QueueLatestNotificationsAsync());
            Assert.Single(await index.GetCaptureDirectoriesAsync(identity.Key));

            await index.ResetTrackingAsync(identity.Key);

            Assert.Equal((0L, 0L), await index.GetCountsAsync());
            Assert.Empty(await index.GetStatusesAsync());
            Assert.Empty(await index.GetPendingNotificationsAsync());
            Assert.Empty(await index.GetNotificationHistoryAsync(identity.Key));
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task StableReallocatedSectorsRemainVisibleWithoutRepeatingNotification()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"hdd-checker-stable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var first = CreateReallocatedPackage("reallocated-1", "2026-01-01T00:00:00Z", 5);
            var identity = DeviceIdentity.FromSnapshot(first.Snapshot);
            var index = new CaptureIndex(Path.Combine(temporaryDirectory, "test.db"));

            await SynchronizeAsync(index, identity, first);
            Assert.Equal(1, await index.QueueLatestNotificationsAsync());

            var stable = CreateReallocatedPackage("reallocated-2", "2026-01-02T00:00:00Z", 5);
            await SynchronizeAsync(index, identity, first, stable);
            Assert.Equal(0, await index.QueueLatestNotificationsAsync());

            var status = Assert.Single(await index.GetStatusesAsync());
            Assert.Equal(FindingSeverity.Attention, status.HighestFindingSeverity);
            Assert.Contains("sectores reasignados: 5", status.HighestFindingMessage);
            Assert.Single(await index.GetNotificationHistoryAsync(identity.Key));

            var increased = CreateReallocatedPackage("reallocated-3", "2026-01-03T00:00:00Z", 7);
            await SynchronizeAsync(index, identity, first, stable, increased);
            Assert.Equal(1, await index.QueueLatestNotificationsAsync());

            var history = await index.GetNotificationHistoryAsync(identity.Key);
            Assert.Equal(2, history.Count);
            Assert.Contains("Incremento: +2", history[0].Message);
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task IndicatorHistoryExplainsPreviousCurrentDeltaAndStablePeriod()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"hdd-checker-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var first = CreateReallocatedPackage("history-1", "2026-01-01T00:00:00Z", 0);
            var changed = CreateReallocatedPackage("history-2", "2026-01-02T00:00:00Z", 5);
            var stable = CreateReallocatedPackage("history-3", "2026-01-05T00:00:00Z", 5);
            var identity = DeviceIdentity.FromSnapshot(first.Snapshot);
            var index = new CaptureIndex(Path.Combine(temporaryDirectory, "test.db"));

            await SynchronizeAsync(index, identity, first, changed, stable);

            var change = Assert.Single(await index.GetIndicatorChangesAsync(identity.Key));
            Assert.Equal("Sectores reasignados", change.Metric);
            Assert.Equal(0, change.PreviousValue);
            Assert.Equal(5, change.CurrentValue);
            Assert.Equal(5, change.Delta);
            Assert.Equal(DateTimeOffset.Parse("2026-01-02T00:00:00Z"), change.ChangedAtUtc);
            Assert.Equal(1, change.StableMeasurements);
            Assert.Equal(TimeSpan.FromDays(3), change.StableDuration);
            Assert.True(change.IsCurrent);
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task MissingInternalDeviceQueuesOnceUntilItReturns()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"hdd-checker-presence-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var package = CreatePackage();
            var identity = DeviceIdentity.FromSnapshot(package.Snapshot);
            var index = new CaptureIndex(Path.Combine(temporaryDirectory, "test.db"));
            await SynchronizeAsync(index, identity, package);

            Assert.Equal(0, await index.UpdatePresenceAsync(CreateCycle(
                "2026-01-01T01:00:00Z", identity.Key)));
            Assert.Equal("Present", Assert.Single(await index.GetStatusesAsync()).MonitoringState);

            Assert.Equal(1, await index.UpdatePresenceAsync(CreateCycle(
                "2026-01-02T01:00:00Z")));
            var missing = Assert.Single(await index.GetPendingNotificationsAsync());
            Assert.Contains("no detectada", missing.Title, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Missing", Assert.Single(await index.GetStatusesAsync()).MonitoringState);
            await index.MarkNotificationDeliveredAsync(missing.EventKey);

            Assert.Equal(0, await index.UpdatePresenceAsync(CreateCycle(
                "2026-01-03T01:00:00Z")));
            Assert.Empty(await index.GetPendingNotificationsAsync());

            Assert.Equal(0, await index.UpdatePresenceAsync(CreateCycle(
                "2026-01-04T01:00:00Z", identity.Key)));
            Assert.Equal(1, await index.UpdatePresenceAsync(CreateCycle(
                "2026-01-05T01:00:00Z")));
            Assert.Single(await index.GetPendingNotificationsAsync());
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task InvestigationIdentifiesStableHistoryAndResumedDegradation()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"hdd-checker-investigation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var first = CreateReallocatedPackage("investigation-1", "2026-01-01T00:00:00Z", 0);
            var changed = CreateReallocatedPackage("investigation-2", "2026-01-02T00:00:00Z", 5);
            var stable = CreateReallocatedPackage("investigation-3", "2026-01-10T00:00:00Z", 5);
            var worsened = CreateReallocatedPackage("investigation-4", "2026-01-23T00:00:00Z", 8);
            var stableAgain = CreateReallocatedPackage("investigation-5", "2026-01-30T00:00:00Z", 8);
            var identity = DeviceIdentity.FromSnapshot(first.Snapshot);
            var index = new CaptureIndex(Path.Combine(temporaryDirectory, "test.db"));
            await SynchronizeAsync(index, identity, first, changed, stable, worsened, stableAgain);

            var investigations = IndicatorInvestigationBuilder.Build(
                await index.GetIndicatorChangesAsync(identity.Key));

            Assert.Equal(2, investigations.Count);
            var latest = investigations[0];
            Assert.Equal(IndicatorConditionState.DegradationResumed, latest.State);
            Assert.Equal(0, latest.BaselineValue);
            Assert.Equal(8, latest.Change.CurrentValue);
            Assert.Equal(8, latest.TotalDelta);
            Assert.Equal(DateTimeOffset.Parse("2026-01-02T00:00:00Z"), latest.PreviousChangeAtUtc);
            Assert.Contains("vuelto a empeorar", latest.Recommendation);
            Assert.Equal(IndicatorConditionState.StableHistory, investigations[1].State);
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    private static async Task SynchronizeAsync(
        CaptureIndex index,
        DeviceIdentity identity,
        params AcquisitionPackage[] packages)
    {
        var captures = packages
            .Select(package => new CaptureCatalogEntry(package.CaptureId, identity, package))
            .ToArray();
        var catalog = new CaptureCatalog(
            [new DeviceCaptureHistory(identity, captures)],
            []);
        await index.SynchronizeAsync(catalog);
    }

    private static AcquisitionPackage CreatePackage()
    {
        const string json = """
        {
          "device": { "name": "/dev/test", "type": "ata", "protocol": "ATA" },
          "model_name": "SYNTHETIC ATA",
          "serial_number": "SYNTHETIC-STORAGE-001",
          "smart_status": { "passed": true },
          "power_on_time": { "hours": 10 },
          "temperature": { "current": 25 }
        }
        """;
        var timestamp = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        return new AcquisitionPackage(
            1,
            "synthetic-capture",
            timestamp,
            new AcquisitionCommandMetadata("smartctl", [], timestamp, timestamp, 0, false),
            SmartctlResultAssessment.FromExitCode(0),
            SmartctlJsonParser.ParseSnapshot(json));
    }

    private static AcquisitionPackage CreateWarningPackage()
    {
        const string json = """
        {
          "device": { "name": "/dev/test", "type": "ata", "protocol": "ATA" },
          "model_name": "SYNTHETIC WARNING ATA",
          "serial_number": "SYNTHETIC-WARNING-001",
          "smart_status": { "passed": true },
          "power_on_time": { "hours": 20 },
          "temperature": { "current": 30 },
          "ata_smart_attributes": {
            "table": [
              { "id": 197, "name": "Current_Pending_Sector", "value": 100,
                "worst": 100, "thresh": 0, "raw": { "value": 2, "string": "2" } }
            ]
          }
        }
        """;
        var timestamp = DateTimeOffset.Parse("2026-01-02T00:00:00Z");
        return new AcquisitionPackage(
            1,
            "synthetic-warning-capture",
            timestamp,
            new AcquisitionCommandMetadata("smartctl", [], timestamp, timestamp, 0, false),
            SmartctlResultAssessment.FromExitCode(0),
            SmartctlJsonParser.ParseSnapshot(json));
    }

    private static AcquisitionPackage CreateReallocatedPackage(
        string captureId,
        string timestampText,
        long reallocatedSectors)
    {
        var json = $$"""
        {
          "device": { "name": "/dev/test", "type": "ata", "protocol": "ATA" },
          "model_name": "SYNTHETIC REALLOCATED ATA",
          "serial_number": "SYNTHETIC-REALLOCATED-001",
          "smart_status": { "passed": true },
          "power_on_time": { "hours": 20 },
          "temperature": { "current": 30 },
          "ata_smart_attributes": {
            "table": [
              { "id": 5, "name": "Reallocated_Sector_Ct", "value": 100,
                "worst": 100, "thresh": 0,
                "raw": { "value": {{reallocatedSectors}}, "string": "{{reallocatedSectors}}" } }
            ]
          }
        }
        """;
        var timestamp = DateTimeOffset.Parse(timestampText);
        return new AcquisitionPackage(
            1,
            captureId,
            timestamp,
            new AcquisitionCommandMetadata("smartctl", [], timestamp, timestamp, 0, false),
            SmartctlResultAssessment.FromExitCode(0),
            SmartctlJsonParser.ParseSnapshot(json));
    }

    private static AcquisitionCycleResult CreateCycle(string timestampText, string? identityKey = null)
    {
        var timestamp = DateTimeOffset.Parse(timestampText);
        var attempts = identityKey is null
            ? Array.Empty<DeviceAcquisitionAttempt>()
            :
            [
                new DeviceAcquisitionAttempt(
                    new SmartctlDevice("/dev/test", "ata", "ATA"),
                    DeviceAcquisitionStatus.Captured,
                    AcquisitionOutcome.Complete,
                    "capture",
                    null,
                    identityKey),
            ];
        return new AcquisitionCycleResult(timestamp, timestamp, attempts, []);
    }
}
