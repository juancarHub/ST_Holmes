using HddChecker.Core.Analysis;

namespace HddChecker.Storage;

public sealed record IndicatorChange(
    string Metric,
    string Unit,
    DateTimeOffset ChangedAtUtc,
    long? PreviousValue,
    long CurrentValue,
    long? Delta,
    FindingSeverity Severity,
    int StableMeasurements,
    TimeSpan StableDuration,
    bool IsCurrent)
{
    public bool IsInitialObservation => PreviousValue is null;
}
