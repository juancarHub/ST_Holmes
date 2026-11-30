using System.Globalization;
using HddChecker.Core.Acquisition;
using HddChecker.Core.Analysis;
using HddChecker.Core.Longitudinal;
using Microsoft.Data.Sqlite;

namespace HddChecker.Storage;

public sealed class CaptureIndex(string databasePath)
{
    public string DatabasePath { get; } = Path.GetFullPath(databasePath);

    public async Task<CaptureIndexSummary> SynchronizeAsync(
        CaptureCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        var parent = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        await using var connection = CreateConnection(SqliteOpenMode.ReadWriteCreate);
        await connection.OpenAsync(cancellationToken);
        await InitializeSchemaAsync(connection, cancellationToken);

        using var transaction = connection.BeginTransaction();
        await ClearIndexAsync(connection, transaction, cancellationToken);
        foreach (var device in catalog.Devices)
        {
            await UpsertDeviceAsync(connection, transaction, device, cancellationToken);
            foreach (var capture in device.Captures)
            {
                await UpsertCaptureAsync(connection, transaction, capture, cancellationToken);
            }

            await ReplaceFindingsAsync(connection, transaction, device, cancellationToken);
        }

        await RemoveDevicesOutsideCatalogAsync(
            connection,
            transaction,
            catalog.Devices.Select(device => device.Identity.Key).ToArray(),
            cancellationToken);

        transaction.Commit();
        return new CaptureIndexSummary(
            catalog.Devices.Count,
            catalog.Devices.Sum(device => device.Captures.Count),
            catalog.Issues.Count);
    }

    private static async Task ClearIndexAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
        DELETE FROM findings;
        DELETE FROM captures;
        """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(long Devices, long Captures)> GetCountsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection(SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(cancellationToken);
        return (
            await ExecuteCountAsync(connection, "devices", cancellationToken),
            await ExecuteCountAsync(connection, "captures", cancellationToken));
    }

    public async Task<IReadOnlyList<string>> GetCaptureDirectoriesAsync(
        string identityKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityKey);
        await using var connection = CreateConnection(SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT directory_path
            FROM captures
            WHERE identity_key = $identity
            ORDER BY captured_at_utc, capture_id;
            """;
        Add(command, "$identity", identityKey);
        var directories = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            directories.Add(reader.GetString(0));
        }

        return directories;
    }

    public async Task ResetTrackingAsync(
        string identityKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityKey);
        await using var connection = CreateConnection(SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(cancellationToken);
        await InitializeSchemaAsync(connection, cancellationToken);
        using var transaction = connection.BeginTransaction();
        foreach (var table in new[] { "notification_events", "findings", "captures", "devices" })
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table} WHERE identity_key = $identity;";
            Add(command, "$identity", identityKey);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();
    }

    public async Task<IReadOnlyList<DeviceStatus>> GetStatusesAsync(
        string? filter = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection(SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
        WITH ranked AS (
            SELECT c.*,
                   ROW_NUMBER() OVER (
                       PARTITION BY c.identity_key
                       ORDER BY c.captured_at_utc DESC, c.capture_id DESC) AS row_number,
                   COUNT(*) OVER (PARTITION BY c.identity_key) AS capture_count
            FROM captures c
        )
        SELECT d.identity_key, d.model_name, d.protocol,
               r.capture_count, r.captured_at_utc, r.smart_passed,
               r.acquisition_outcome, r.power_on_hours, r.temperature_celsius,
               r.remaining_life_percent, r.nvme_available_spare_percent,
               r.reallocated_sectors, r.pending_sectors, r.nvme_media_errors,
               d.monitoring_state, d.last_seen_utc, d.last_attempt_utc,
               d.monitoring_error, f.severity, f.message
        FROM devices d
        JOIN ranked r ON r.identity_key = d.identity_key AND r.row_number = 1
        LEFT JOIN findings f ON f.rowid = (
            SELECT candidate.rowid
            FROM findings candidate
            WHERE candidate.identity_key = d.identity_key
              AND candidate.current_capture_id = r.capture_id
            ORDER BY candidate.severity DESC, candidate.code
            LIMIT 1)
        WHERE $filter IS NULL
           OR d.identity_key LIKE '%' || $filter || '%' COLLATE NOCASE
           OR d.model_name LIKE '%' || $filter || '%' COLLATE NOCASE
        ORDER BY d.model_name, d.identity_key;
        """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "$filter", string.IsNullOrWhiteSpace(filter) ? null : filter);
        var statuses = new List<DeviceStatus>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            statuses.Add(new DeviceStatus(
                reader.GetString(0),
                GetNullableString(reader, 1),
                GetNullableString(reader, 2),
                reader.GetInt64(3),
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                GetNullableBoolean(reader, 5),
                reader.GetString(6),
                GetNullableInt64(reader, 7),
                GetNullableInt32(reader, 8),
                GetNullableInt32(reader, 9),
                GetNullableInt32(reader, 10),
                GetNullableInt64(reader, 11),
                GetNullableInt64(reader, 12),
                GetNullableInt64(reader, 13),
                reader.GetString(14),
                GetNullableDateTimeOffset(reader, 15),
                GetNullableDateTimeOffset(reader, 16),
                GetNullableString(reader, 17),
                reader.IsDBNull(18) ? null : (FindingSeverity)reader.GetInt32(18),
                GetNullableString(reader, 19)));
        }

        return statuses;
    }

    public async Task<int> UpdatePresenceAsync(
        AcquisitionCycleResult cycle,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection(SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(cancellationToken);
        await InitializeSchemaAsync(connection, cancellationToken);

        var presentIdentities = cycle.Attempts
            .Where(attempt => attempt.Status is
                DeviceAcquisitionStatus.Captured or DeviceAcquisitionStatus.DuplicateRoute)
            .Select(attempt => attempt.IdentityKey)
            .Where(identity => !string.IsNullOrWhiteSpace(identity))
            .Select(identity => identity!)
            .ToHashSet(StringComparer.Ordinal);
        var expectedIdentities = await ReadExpectedIdentitiesAsync(connection, cancellationToken);
        var missingIdentities = expectedIdentities
            .Where(identity => !presentIdentities.Contains(identity))
            .ToArray();

        using var transaction = connection.BeginTransaction();
        await using (var missing = connection.CreateCommand())
        {
            missing.Transaction = transaction;
            missing.CommandText = """
                UPDATE devices
                SET monitoring_state = 'Missing',
                    last_attempt_utc = $attempt,
                    monitoring_error = 'La unidad no apareció o no pudo identificarse en el último ciclo.';
                """;
            Add(missing, "$attempt", FormatTimestamp(cycle.CompletedAtUtc));
            await missing.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var identity in presentIdentities)
        {
            await using var present = connection.CreateCommand();
            present.Transaction = transaction;
            present.CommandText = """
                UPDATE devices
                SET monitoring_state = 'Present',
                    last_seen_utc = $seen,
                    last_attempt_utc = $seen,
                    monitoring_error = NULL
                WHERE identity_key = $identity;
                """;
            Add(present, "$seen", FormatTimestamp(cycle.CompletedAtUtc));
            Add(present, "$identity", identity);
            await present.ExecuteNonQueryAsync(cancellationToken);
        }

        var queued = 0;
        foreach (var identity in missingIdentities)
        {
            await using var notification = connection.CreateCommand();
            notification.Transaction = transaction;
            notification.CommandText = """
                INSERT OR IGNORE INTO notification_events (
                    event_key, identity_key, model_name, capture_id, severity,
                    title, message, recommendation, created_at_utc, delivered_at_utc)
                SELECT $event_key, d.identity_key,
                       COALESCE(d.model_name, 'Unidad sin nombre'),
                       COALESCE((SELECT c.capture_id FROM captures c
                                 WHERE c.identity_key = d.identity_key
                                 ORDER BY c.captured_at_utc DESC, c.capture_id DESC LIMIT 1), ''),
                       $severity,
                       'Unidad interna no detectada',
                       'La unidad no apareció o no pudo identificarse en el último ciclo de supervisión.',
                       'Comprueba en Windows y en la BIOS/UEFI si la unidad sigue conectada y accesible.',
                       $created,
                       NULL
                FROM devices d
                WHERE d.identity_key = $identity;
                """;
            Add(notification, "$event_key", $"{identity}|missing|{cycle.CompletedAtUtc:O}");
            Add(notification, "$identity", identity);
            Add(notification, "$severity", (int)FindingSeverity.Warning);
            Add(notification, "$created", FormatTimestamp(cycle.CompletedAtUtc));
            queued += await notification.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();
        return queued;
    }

    public async Task<IReadOnlyList<DeviceMeasurement>> GetMeasurementsAsync(
        string identityKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityKey);
        await using var connection = CreateConnection(SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
        SELECT capture_id, captured_at_utc, acquisition_outcome, smart_passed,
               power_on_hours, temperature_celsius, remaining_life_percent,
               nvme_available_spare_percent, nvme_unsafe_shutdowns,
               nvme_error_log_entries, reallocated_sectors, pending_sectors,
               offline_uncorrectable_sectors, reported_uncorrectable_errors,
               nvme_media_errors, sata_crc_errors
        FROM captures
        WHERE identity_key = $identity_key
        ORDER BY captured_at_utc DESC, capture_id DESC;
        """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "$identity_key", identityKey);
        var measurements = new List<DeviceMeasurement>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            measurements.Add(new DeviceMeasurement(
                reader.GetString(0),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                reader.GetString(2),
                GetNullableBoolean(reader, 3),
                GetNullableInt64(reader, 4),
                GetNullableInt32(reader, 5),
                GetNullableInt32(reader, 6),
                GetNullableInt32(reader, 7),
                GetNullableInt64(reader, 8),
                GetNullableInt64(reader, 9),
                GetNullableInt64(reader, 10),
                GetNullableInt64(reader, 11),
                GetNullableInt64(reader, 12),
                GetNullableInt64(reader, 13),
                GetNullableInt64(reader, 14),
                GetNullableInt64(reader, 15)));
        }

        return measurements;
    }

    public async Task<IReadOnlyList<IndicatorChange>> GetIndicatorChangesAsync(
        string identityKey,
        CancellationToken cancellationToken = default)
    {
        var measurements = (await GetMeasurementsAsync(identityKey, cancellationToken))
            .OrderBy(measurement => measurement.CapturedAtUtc)
            .ToArray();
        if (measurements.Length == 0)
        {
            return [];
        }

        var metrics = new IndicatorMetric[]
        {
            new("Sectores reasignados", string.Empty, FindingSeverity.Attention, true,
                measurement => measurement.ReallocatedSectors),
            new("Sectores pendientes", string.Empty, FindingSeverity.Warning, true,
                measurement => measurement.PendingSectors),
            new("Sectores irrecuperables", string.Empty, FindingSeverity.Warning, true,
                measurement => measurement.OfflineUncorrectableSectors),
            new("Errores no corregibles", string.Empty, FindingSeverity.Warning, true,
                measurement => measurement.ReportedUncorrectableErrors),
            new("Errores físicos NVMe", string.Empty, FindingSeverity.Warning, true,
                measurement => measurement.NvmeMediaErrors),
            new("Entradas del registro NVMe", string.Empty, FindingSeverity.Attention, true,
                measurement => measurement.NvmeErrorLogEntries),
            new("Errores CRC SATA", string.Empty, FindingSeverity.Attention, true,
                measurement => measurement.SataCrcErrors),
            new("Apagados inseguros NVMe", string.Empty, FindingSeverity.Information, true,
                measurement => measurement.NvmeUnsafeShutdowns),
            new("Vida restante", "%", FindingSeverity.Information, false,
                measurement => measurement.RemainingLifePercent),
            new("Reserva NVMe disponible", "%", FindingSeverity.Attention, false,
                measurement => measurement.NvmeAvailableSparePercent),
        };

        var changes = new List<IndicatorChange>();
        foreach (var metric in metrics)
        {
            AddIndicatorChanges(changes, measurements, metric);
        }

        return changes
            .OrderByDescending(change => change.ChangedAtUtc)
            .ThenByDescending(change => change.Severity)
            .ThenBy(change => change.Metric)
            .ToArray();
    }

    private static void AddIndicatorChanges(
        ICollection<IndicatorChange> changes,
        IReadOnlyList<DeviceMeasurement> measurements,
        IndicatorMetric metric)
    {
        var known = measurements
            .Select((measurement, index) => new
            {
                Measurement = measurement,
                Index = index,
                Value = metric.SelectValue(measurement),
            })
            .Where(item => item.Value is not null)
            .ToArray();
        if (known.Length == 0)
        {
            return;
        }

        if (metric.IsErrorCounter && known[0].Value > 0)
        {
            AddChange(changes, measurements, metric, known[0].Index, null, known[0].Value!.Value);
        }

        for (var index = 1; index < known.Length; index++)
        {
            var previous = known[index - 1].Value!.Value;
            var current = known[index].Value!.Value;
            var relevant = metric.IsErrorCounter ? current != previous : current < previous;
            if (relevant)
            {
                AddChange(changes, measurements, metric, known[index].Index, previous, current);
            }
        }
    }

    private static void AddChange(
        ICollection<IndicatorChange> changes,
        IReadOnlyList<DeviceMeasurement> measurements,
        IndicatorMetric metric,
        int measurementIndex,
        long? previous,
        long current)
    {
        var changedAt = measurements[measurementIndex].CapturedAtUtc;
        var stableMeasurements = 0;
        var stableUntil = measurements[^1].CapturedAtUtc;
        var isCurrent = true;
        for (var index = measurementIndex + 1; index < measurements.Count; index++)
        {
            var value = metric.SelectValue(measurements[index]);
            if (value is null)
            {
                continue;
            }

            if (value.Value != current)
            {
                stableUntil = measurements[index].CapturedAtUtc;
                isCurrent = false;
                break;
            }

            stableMeasurements++;
        }

        changes.Add(new IndicatorChange(
            metric.Name,
            metric.Unit,
            changedAt,
            previous,
            current,
            previous is null ? null : current - previous.Value,
            metric.Severity,
            stableMeasurements,
            stableUntil - changedAt,
            isCurrent));
    }

    private sealed record IndicatorMetric(
        string Name,
        string Unit,
        FindingSeverity Severity,
        bool IsErrorCounter,
        Func<DeviceMeasurement, long?> SelectValue);

    public async Task<int> QueueLatestNotificationsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection(SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
        WITH eligible_findings AS (
            SELECT f.identity_key,
                   f.previous_capture_id,
                   f.current_capture_id,
                   f.code,
                   f.severity,
                   f.message
            FROM findings f
            JOIN devices current_device ON current_device.identity_key = f.identity_key
            JOIN captures current_capture
              ON current_capture.identity_key = f.identity_key
             AND current_capture.capture_id = f.current_capture_id
            WHERE f.severity >= $minimum_severity
              AND current_capture.captured_at_utc = current_device.latest_capture_utc
              AND (
                  f.previous_capture_id <> f.current_capture_id
                  OR NOT EXISTS (
                      SELECT 1
                      FROM findings previous_finding
                      WHERE previous_finding.identity_key = f.identity_key
                        AND previous_finding.current_capture_id = (
                            SELECT previous_capture.capture_id
                            FROM captures previous_capture
                            WHERE previous_capture.identity_key = f.identity_key
                              AND (
                                  previous_capture.captured_at_utc < current_capture.captured_at_utc
                                  OR (
                                      previous_capture.captured_at_utc = current_capture.captured_at_utc
                                      AND previous_capture.capture_id < current_capture.capture_id))
                            ORDER BY previous_capture.captured_at_utc DESC,
                                     previous_capture.capture_id DESC
                            LIMIT 1)
                        AND previous_finding.previous_capture_id = previous_finding.current_capture_id
                        AND previous_finding.code = f.code
                        AND previous_finding.message = f.message))
        ),
        latest_findings AS (
            SELECT f.identity_key,
                   f.current_capture_id,
                   MAX(f.severity) AS severity,
                   GROUP_CONCAT(f.message, ' ') AS message
            FROM eligible_findings f
            GROUP BY f.identity_key, f.current_capture_id
        )
        INSERT OR IGNORE INTO notification_events (
            event_key, identity_key, model_name, capture_id, severity,
            title, message, recommendation, created_at_utc, delivered_at_utc)
        SELECT f.identity_key || '|' || f.current_capture_id || '|summary',
               f.identity_key,
               COALESCE(d.model_name, 'Unidad sin nombre'),
               f.current_capture_id,
               f.severity,
               CASE f.severity
                   WHEN 3 THEN 'Problema crítico de almacenamiento'
                   WHEN 2 THEN 'Advertencia de almacenamiento'
                   ELSE 'Indicador que requiere atención'
               END,
               f.message,
               CASE f.severity
                   WHEN 3 THEN 'Comprueba la copia de seguridad y planifica la sustitución inmediata.'
                   WHEN 2 THEN 'Comprueba la copia de seguridad y revisa esta unidad lo antes posible.'
                   ELSE 'Mantén la supervisión y revisa si el indicador continúa aumentando.'
               END,
               $created_at_utc,
               NULL
        FROM latest_findings f
        JOIN devices d ON d.identity_key = f.identity_key
        ;
        """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "$created_at_utc", FormatTimestamp(DateTimeOffset.UtcNow));
        Add(command, "$minimum_severity", (int)FindingSeverity.Attention);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingNotification>> GetPendingNotificationsAsync(
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        await using var connection = CreateConnection(SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
        SELECT event_key, identity_key, model_name, capture_id, severity,
               title, message, recommendation, created_at_utc
        FROM notification_events
        WHERE delivered_at_utc IS NULL
        ORDER BY severity DESC, created_at_utc, event_key
        LIMIT $limit;
        """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "$limit", limit);
        var notifications = new List<PendingNotification>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notifications.Add(new PendingNotification(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                (FindingSeverity)reader.GetInt32(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture)));
        }

        return notifications;
    }

    public async Task MarkNotificationDeliveredAsync(
        string eventKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);
        await using var connection = CreateConnection(SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
        UPDATE notification_events
        SET delivered_at_utc = COALESCE(delivered_at_utc, $delivered_at_utc)
        WHERE event_key = $event_key;
        """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "$delivered_at_utc", FormatTimestamp(DateTimeOffset.UtcNow));
        Add(command, "$event_key", eventKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<NotificationHistoryEntry>> GetNotificationHistoryAsync(
        string? identityKey = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        await using var connection = CreateConnection(SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
        SELECT event_key, identity_key, model_name, capture_id, severity,
               title, message, recommendation, created_at_utc
        FROM notification_events
        WHERE $identity_key IS NULL OR identity_key = $identity_key
        ORDER BY created_at_utc DESC, severity DESC, event_key
        LIMIT $limit;
        """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "$identity_key", string.IsNullOrWhiteSpace(identityKey) ? null : identityKey);
        Add(command, "$limit", limit);
        var entries = new List<NotificationHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new NotificationHistoryEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                (FindingSeverity)reader.GetInt32(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture)));
        }

        return entries;
    }

    private static async Task InitializeSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = """
        PRAGMA foreign_keys = ON;
        CREATE TABLE IF NOT EXISTS devices (
            identity_key TEXT PRIMARY KEY,
            identity_kind TEXT NOT NULL,
            identity_value TEXT NOT NULL,
            model_name TEXT,
            serial_number TEXT,
            wwn TEXT,
            protocol TEXT,
            capacity_bytes INTEGER,
            first_capture_utc TEXT NOT NULL,
            latest_capture_utc TEXT NOT NULL,
            monitoring_state TEXT NOT NULL DEFAULT 'Unknown',
            last_seen_utc TEXT,
            last_attempt_utc TEXT,
            monitoring_error TEXT
        );
        CREATE TABLE IF NOT EXISTS captures (
            identity_key TEXT NOT NULL,
            capture_id TEXT NOT NULL,
            captured_at_utc TEXT NOT NULL,
            directory_path TEXT NOT NULL UNIQUE,
            schema_version INTEGER NOT NULL,
            acquisition_outcome TEXT NOT NULL,
            smartctl_exit_status TEXT NOT NULL,
            smart_passed INTEGER,
            power_on_hours INTEGER,
            power_cycle_count INTEGER,
            load_cycle_count INTEGER,
            temperature_celsius INTEGER,
            remaining_life_percent INTEGER,
            nvme_available_spare_percent INTEGER,
            nvme_data_units_read INTEGER,
            nvme_data_units_written INTEGER,
            nvme_unsafe_shutdowns INTEGER,
            nvme_media_errors INTEGER,
            nvme_error_log_entries INTEGER,
            reallocated_sectors INTEGER,
            pending_sectors INTEGER,
            offline_uncorrectable_sectors INTEGER,
            reported_uncorrectable_errors INTEGER,
            sata_crc_errors INTEGER,
            PRIMARY KEY (identity_key, capture_id),
            FOREIGN KEY (identity_key) REFERENCES devices(identity_key)
        );
        CREATE INDEX IF NOT EXISTS ix_captures_identity_time
            ON captures(identity_key, captured_at_utc);
        CREATE TABLE IF NOT EXISTS findings (
            identity_key TEXT NOT NULL,
            previous_capture_id TEXT NOT NULL,
            current_capture_id TEXT NOT NULL,
            code TEXT NOT NULL,
            severity INTEGER NOT NULL,
            message TEXT NOT NULL,
            PRIMARY KEY (identity_key, current_capture_id, code, message),
            FOREIGN KEY (identity_key) REFERENCES devices(identity_key)
        );
        CREATE INDEX IF NOT EXISTS ix_findings_identity_capture
            ON findings(identity_key, current_capture_id, severity DESC);
        CREATE TABLE IF NOT EXISTS notification_events (
            event_key TEXT PRIMARY KEY,
            identity_key TEXT NOT NULL,
            model_name TEXT NOT NULL,
            capture_id TEXT NOT NULL,
            severity INTEGER NOT NULL,
            title TEXT NOT NULL,
            message TEXT NOT NULL,
            recommendation TEXT NOT NULL,
            created_at_utc TEXT NOT NULL,
            delivered_at_utc TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_notification_events_pending
            ON notification_events(delivered_at_utc, severity DESC, created_at_utc);
        PRAGMA user_version = 4;
        """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureColumnAsync(
            connection, "devices", "monitoring_state", "TEXT NOT NULL DEFAULT 'Unknown'", cancellationToken);
        await EnsureColumnAsync(
            connection, "devices", "last_seen_utc", "TEXT", cancellationToken);
        await EnsureColumnAsync(
            connection, "devices", "last_attempt_utc", "TEXT", cancellationToken);
        await EnsureColumnAsync(
            connection, "devices", "monitoring_error", "TEXT", cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        await using var inspect = connection.CreateCommand();
        inspect.CommandText = $"PRAGMA table_info({table});";
        var exists = false;
        await using (var reader = await inspect.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (exists)
        {
            return;
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> ReadExpectedIdentitiesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT identity_key FROM devices WHERE monitoring_state <> 'Missing';";
        var identities = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            identities.Add(reader.GetString(0));
        }

        return identities;
    }

    private static async Task RemoveDevicesOutsideCatalogAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> identities,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (identities.Count == 0)
        {
            command.CommandText = "DELETE FROM devices;";
        }
        else
        {
            var parameters = identities.Select((_, index) => $"$identity{index}").ToArray();
            command.CommandText = $"DELETE FROM devices WHERE identity_key NOT IN ({string.Join(", ", parameters)});";
            for (var index = 0; index < identities.Count; index++)
            {
                Add(command, parameters[index], identities[index]);
            }
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertDeviceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DeviceCaptureHistory device,
        CancellationToken cancellationToken)
    {
        const string sql = """
        INSERT INTO devices (
            identity_key, identity_kind, identity_value, model_name, serial_number,
            wwn, protocol, capacity_bytes, first_capture_utc, latest_capture_utc)
        VALUES (
            $key, $kind, $value, $model, $serial,
            $wwn, $protocol, $capacity, $first, $latest)
        ON CONFLICT(identity_key) DO UPDATE SET
            model_name = excluded.model_name,
            serial_number = excluded.serial_number,
            wwn = excluded.wwn,
            protocol = excluded.protocol,
            capacity_bytes = excluded.capacity_bytes,
            first_capture_utc = MIN(devices.first_capture_utc, excluded.first_capture_utc),
            latest_capture_utc = MAX(devices.latest_capture_utc, excluded.latest_capture_utc);
        """;
        var snapshot = device.Latest.Package.Snapshot;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Add(command, "$key", device.Identity.Key);
        Add(command, "$kind", device.Identity.Kind);
        Add(command, "$value", device.Identity.Value);
        Add(command, "$model", snapshot.ModelName);
        Add(command, "$serial", snapshot.SerialNumber);
        Add(command, "$wwn", snapshot.WorldWideName);
        Add(command, "$protocol", snapshot.Protocol);
        Add(command, "$capacity", snapshot.CapacityBytes);
        Add(command, "$first", FormatTimestamp(device.First.Package.CapturedAtUtc));
        Add(command, "$latest", FormatTimestamp(device.Latest.Package.CapturedAtUtc));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertCaptureAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CaptureCatalogEntry capture,
        CancellationToken cancellationToken)
    {
        const string sql = """
        INSERT INTO captures (
            identity_key, capture_id, captured_at_utc, directory_path, schema_version,
            acquisition_outcome, smartctl_exit_status, smart_passed, power_on_hours,
            power_cycle_count, load_cycle_count, temperature_celsius,
            remaining_life_percent, nvme_available_spare_percent, nvme_data_units_read,
            nvme_data_units_written, nvme_unsafe_shutdowns, nvme_media_errors,
            nvme_error_log_entries, reallocated_sectors, pending_sectors,
            offline_uncorrectable_sectors, reported_uncorrectable_errors, sata_crc_errors)
        VALUES (
            $identity, $capture, $timestamp, $path, $schema,
            $outcome, $exit, $smart, $hours,
            $cycles, $loadCycles, $temperature,
            $life, $spare, $read,
            $written, $unsafe, $media,
            $errorLog, $reallocated, $pending,
            $uncorrectable, $reported, $crc)
        ON CONFLICT(identity_key, capture_id) DO UPDATE SET
            captured_at_utc = excluded.captured_at_utc,
            directory_path = excluded.directory_path,
            schema_version = excluded.schema_version,
            acquisition_outcome = excluded.acquisition_outcome,
            smartctl_exit_status = excluded.smartctl_exit_status,
            smart_passed = excluded.smart_passed,
            power_on_hours = excluded.power_on_hours,
            power_cycle_count = excluded.power_cycle_count,
            load_cycle_count = excluded.load_cycle_count,
            temperature_celsius = excluded.temperature_celsius,
            remaining_life_percent = excluded.remaining_life_percent,
            nvme_available_spare_percent = excluded.nvme_available_spare_percent,
            nvme_data_units_read = excluded.nvme_data_units_read,
            nvme_data_units_written = excluded.nvme_data_units_written,
            nvme_unsafe_shutdowns = excluded.nvme_unsafe_shutdowns,
            nvme_media_errors = excluded.nvme_media_errors,
            nvme_error_log_entries = excluded.nvme_error_log_entries,
            reallocated_sectors = excluded.reallocated_sectors,
            pending_sectors = excluded.pending_sectors,
            offline_uncorrectable_sectors = excluded.offline_uncorrectable_sectors,
            reported_uncorrectable_errors = excluded.reported_uncorrectable_errors,
            sata_crc_errors = excluded.sata_crc_errors;
        """;
        var package = capture.Package;
        var snapshot = package.Snapshot;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Add(command, "$identity", capture.Identity.Key);
        Add(command, "$capture", package.CaptureId);
        Add(command, "$timestamp", FormatTimestamp(package.CapturedAtUtc));
        Add(command, "$path", capture.DirectoryPath);
        Add(command, "$schema", package.SchemaVersion);
        Add(command, "$outcome", package.Assessment.Outcome.ToString());
        Add(command, "$exit", package.Assessment.ExitStatus.ToString());
        Add(command, "$smart", snapshot.SmartPassed is null ? null : snapshot.SmartPassed.Value ? 1 : 0);
        Add(command, "$hours", snapshot.PowerOnHours);
        Add(command, "$cycles", snapshot.PowerCycleCount);
        Add(command, "$loadCycles", snapshot.LoadCycleCount);
        Add(command, "$temperature", snapshot.TemperatureCelsius);
        Add(command, "$life", snapshot.RemainingLifePercent);
        Add(command, "$spare", snapshot.NvmeAvailableSparePercent);
        Add(command, "$read", snapshot.NvmeDataUnitsRead);
        Add(command, "$written", snapshot.NvmeDataUnitsWritten);
        Add(command, "$unsafe", snapshot.NvmeUnsafeShutdowns);
        Add(command, "$media", snapshot.NvmeMediaErrors);
        Add(command, "$errorLog", snapshot.NvmeErrorLogEntries);
        Add(command, "$reallocated", snapshot.ReallocatedSectors);
        Add(command, "$pending", snapshot.PendingSectors);
        Add(command, "$uncorrectable", snapshot.OfflineUncorrectableSectors);
        Add(command, "$reported", snapshot.ReportedUncorrectableErrors);
        Add(command, "$crc", snapshot.SataCrcErrors);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReplaceFindingsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DeviceCaptureHistory device,
        CancellationToken cancellationToken)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM findings WHERE identity_key = $identity;";
            Add(delete, "$identity", device.Identity.Key);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        var trend = LongitudinalTrend.FromHistory(device);
        foreach (var capture in device.Captures)
        {
            foreach (var finding in SnapshotRuleEvaluator.Evaluate(capture.Package.Snapshot))
            {
                await InsertFindingAsync(
                    connection,
                    transaction,
                    device.Identity.Key,
                    capture.Package.CaptureId,
                    capture.Package.CaptureId,
                    finding,
                    cancellationToken);
            }
        }

        for (var index = 0; index < trend.Intervals.Count; index++)
        {
            var interval = trend.Intervals[index];
            var previousCaptureId = device.Captures[index].Package.CaptureId;
            var currentCaptureId = device.Captures[index + 1].Package.CaptureId;
            foreach (var finding in interval.Findings)
            {
                await InsertFindingAsync(
                    connection,
                    transaction,
                    device.Identity.Key,
                    previousCaptureId,
                    currentCaptureId,
                    finding,
                    cancellationToken);
            }
        }
    }

    private static async Task InsertFindingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string identityKey,
        string previousCaptureId,
        string currentCaptureId,
        TrendFinding finding,
        CancellationToken cancellationToken)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO findings (
                identity_key, previous_capture_id, current_capture_id,
                code, severity, message)
            VALUES ($identity, $previous, $current, $code, $severity, $message);
            """;
        Add(insert, "$identity", identityKey);
        Add(insert, "$previous", previousCaptureId);
        Add(insert, "$current", currentCaptureId);
        Add(insert, "$code", finding.Code);
        Add(insert, "$severity", (int)finding.Severity);
        Add(insert, "$message", finding.Message);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static async Task<long> ExecuteCountAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private SqliteConnection CreateConnection(SqliteOpenMode mode)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = mode,
            Pooling = false,
        };
        return new SqliteConnection(builder.ToString());
    }

    private static string? GetNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static long? GetNullableInt64(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static int? GetNullableInt32(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static bool? GetNullableBoolean(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal) != 0;

    private static DateTimeOffset? GetNullableDateTimeOffset(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture);
}
