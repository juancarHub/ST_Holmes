namespace HddChecker.Storage;

public sealed record IndicatorInvestigation(
    IndicatorChange Change,
    long BaselineValue,
    DateTimeOffset? PreviousChangeAtUtc,
    IndicatorConditionState State,
    string Recommendation)
{
    public long TotalDelta => Change.CurrentValue - BaselineValue;
}
