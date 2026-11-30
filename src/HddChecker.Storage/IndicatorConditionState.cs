namespace HddChecker.Storage;

public enum IndicatorConditionState
{
    InitialObservation,
    RecentChange,
    StableHistory,
    DegradationResumed,
    ImprovementObserved,
}
