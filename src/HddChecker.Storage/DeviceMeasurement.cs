namespace HddChecker.Storage;

public sealed record DeviceMeasurement(
    string CaptureId,
    DateTimeOffset CapturedAtUtc,
    string AcquisitionOutcome,
    bool? SmartPassed,
    long? PowerOnHours,
    int? TemperatureCelsius,
    int? RemainingLifePercent,
    int? NvmeAvailableSparePercent,
    long? NvmeUnsafeShutdowns,
    long? NvmeErrorLogEntries,
    long? ReallocatedSectors,
    long? PendingSectors,
    long? OfflineUncorrectableSectors,
    long? ReportedUncorrectableErrors,
    long? NvmeMediaErrors,
    long? SataCrcErrors);
