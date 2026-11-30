using HddChecker.Core.Analysis;

namespace HddChecker.Storage;

public static class IndicatorInvestigationBuilder
{
    public static IReadOnlyList<IndicatorInvestigation> Build(
        IReadOnlyList<IndicatorChange> changes)
    {
        var investigations = new List<IndicatorInvestigation>();
        foreach (var group in changes.GroupBy(change => change.Metric))
        {
            var ordered = group.OrderBy(change => change.ChangedAtUtc).ToArray();
            var baseline = ordered[0].PreviousValue ?? ordered[0].CurrentValue;
            for (var index = 0; index < ordered.Length; index++)
            {
                var change = ordered[index];
                var hasPreviousChange = index > 0;
                investigations.Add(new IndicatorInvestigation(
                    change,
                    baseline,
                    hasPreviousChange ? ordered[index - 1].ChangedAtUtc : null,
                    DetermineState(change, hasPreviousChange),
                    BuildRecommendation(change, hasPreviousChange)));
            }
        }

        return investigations
            .OrderByDescending(investigation => investigation.Change.ChangedAtUtc)
            .ThenBy(investigation => investigation.Change.Metric)
            .ToArray();
    }

    private static IndicatorConditionState DetermineState(
        IndicatorChange change,
        bool hasPreviousChange)
    {
        if (change.IsInitialObservation)
        {
            return change.StableMeasurements > 0
                ? IndicatorConditionState.StableHistory
                : IndicatorConditionState.InitialObservation;
        }

        var degradation = IsDegradation(change);
        if (degradation && hasPreviousChange)
        {
            return IndicatorConditionState.DegradationResumed;
        }

        if (!degradation && change.Metric == "Sectores pendientes")
        {
            return IndicatorConditionState.ImprovementObserved;
        }

        return change.StableMeasurements > 0
            ? IndicatorConditionState.StableHistory
            : IndicatorConditionState.RecentChange;
    }

    private static bool IsDegradation(IndicatorChange change) =>
        change.Delta is long delta &&
        (change.Metric is "Vida restante" or "Reserva NVMe disponible" ? delta < 0 : delta > 0);

    private static string BuildRecommendation(IndicatorChange change, bool hasPreviousChange)
    {
        if (IsDegradation(change) && hasPreviousChange)
        {
            return "El indicador ha vuelto a empeorar. Comprueba la copia de seguridad y revisa la unidad lo antes posible.";
        }

        if (change.StableMeasurements > 0)
        {
            return "El antecedente permanece estable. Mantén la copia de seguridad y continúa la supervisión periódica.";
        }

        return change.Severity >= FindingSeverity.Warning
            ? "Comprueba la copia de seguridad y observa las próximas mediciones para confirmar si el indicador continúa aumentando."
            : "Mantén la supervisión y comprueba si el indicador vuelve a cambiar.";
    }
}
