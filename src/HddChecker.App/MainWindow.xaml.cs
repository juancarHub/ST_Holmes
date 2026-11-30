using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HddChecker.Core.Analysis;
using HddChecker.Core.Smartctl;
using HddChecker.Storage;

namespace HddChecker.App;

public partial class MainWindow : Window
{
    private readonly string dataRoot;
    private readonly string databasePath;
    private readonly ObservableCollection<DeviceStatusView> devices = [];
    private readonly ObservableCollection<MeasurementView> measurements = [];
    private readonly ObservableCollection<IndicatorChangeView> incidents = [];
    private IReadOnlyList<DeviceMeasurement> timelineEntries = [];
    private readonly DispatcherTimer refreshTimer;
    private bool refreshing;
    private static readonly IReadOnlyList<MetricOption> MetricOptions =
    [
        new("Temperatura", "°C", measurement => measurement.TemperatureCelsius),
        new("Horas de funcionamiento", "h", measurement => measurement.PowerOnHours),
        new("Vida restante", "%", measurement => measurement.RemainingLifePercent),
        new("Sectores reasignados", string.Empty, measurement => measurement.ReallocatedSectors),
        new("Sectores pendientes", string.Empty, measurement => measurement.PendingSectors),
        new("Errores de medios NVMe", string.Empty, measurement => measurement.NvmeMediaErrors),
    ];

    public MainWindow(string dataRoot)
    {
        InitializeComponent();
        this.dataRoot = Path.GetFullPath(dataRoot);
        var renamedDatabase = Path.Combine(this.dataRoot, "data", "st-holmes.db");
        var legacyDatabase = Path.Combine(this.dataRoot, "data", "hdd-checker.db");
        databasePath = File.Exists(renamedDatabase) ? renamedDatabase : legacyDatabase;
        DevicesList.ItemsSource = devices;
        TimelineGrid.ItemsSource = measurements;
        IncidentGrid.ItemsSource = incidents;
        DetailsScrollViewer.AddHandler(
            Mouse.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(DetailsScrollViewer_PreviewMouseWheel),
            handledEventsToo: true);
        MetricSelector.ItemsSource = MetricOptions;
        MetricSelector.SelectedIndex = 0;
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        refreshTimer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => await RefreshAsync();
        Loaded += (_, _) => refreshTimer.Start();
        Closed += (_, _) => refreshTimer.Stop();
    }

    private void DetailsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        const double pixelsPerWheelStep = 64;
        var wheelSteps = e.Delta / (double)Mouse.MouseWheelDeltaForOneLine;
        var distance = Math.Max(Math.Abs(wheelSteps * pixelsPerWheelStep), 32);
        DetailsScrollViewer.ScrollToVerticalOffset(
            DetailsScrollViewer.VerticalOffset - (Math.Sign(e.Delta) * distance));
        e.Handled = true;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void ResetTracking_Click(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceStatusView device)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            $"Se reiniciará el seguimiento de:\n\n{device.ModelName}\n{device.IdentityKey}\n\n" +
            "La cronología y los avisos anteriores dejarán de aparecer. Las capturas se conservarán " +
            "en el archivo de reinicios y la próxima supervisión será la nueva medición inicial.\n\n" +
            "¿Quieres continuar?",
            "Reiniciar seguimiento",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        ResetTrackingButton.IsEnabled = false;
        refreshTimer.Stop();
        try
        {
            var index = new CaptureIndex(databasePath);
            var directories = await index.GetCaptureDirectoriesAsync(device.IdentityKey);
            var archiveDirectory = Path.Combine(
                dataRoot,
                "archive",
                $"tracking-reset-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}");
            var moved = ArchiveCaptureDirectories(directories, archiveDirectory);
            try
            {
                await index.ResetTrackingAsync(device.IdentityKey);
            }
            catch
            {
                RestoreCaptureDirectories(moved);
                throw;
            }

            await RefreshAsync();
            MessageBox.Show(
                $"El seguimiento de {device.ModelName} se ha reiniciado.\n\n" +
                $"Capturas archivadas: {moved.Count}\nArchivo: {archiveDirectory}",
                "Seguimiento reiniciado",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"No se pudo reiniciar el seguimiento. No se ha eliminado ninguna captura.\n\n{exception.Message}",
                "No se pudo completar la operación",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            ResetTrackingButton.IsEnabled = true;
            refreshTimer.Start();
        }
    }

    private List<(string Original, string Archived)> ArchiveCaptureDirectories(
        IReadOnlyList<string> directories,
        string archiveDirectory)
    {
        var capturesRoot = Path.GetFullPath(Path.Combine(dataRoot, "captures"));
        var capturesPrefix = capturesRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var moved = new List<(string Original, string Archived)>();
        try
        {
            foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var source = Path.GetFullPath(directory);
                if (!source.StartsWith(capturesPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"La captura está fuera de la carpeta supervisada: {source}");
                }

                if (!Directory.Exists(source))
                {
                    continue;
                }

                Directory.CreateDirectory(archiveDirectory);
                var destination = Path.Combine(archiveDirectory, Path.GetFileName(source));
                if (Directory.Exists(destination))
                {
                    throw new IOException($"Ya existe una captura archivada con el nombre {Path.GetFileName(source)}.");
                }

                Directory.Move(source, destination);
                moved.Add((source, destination));
            }

            return moved;
        }
        catch
        {
            RestoreCaptureDirectories(moved);
            throw;
        }
    }

    private static void RestoreCaptureDirectories(
        IReadOnlyList<(string Original, string Archived)> moved)
    {
        foreach (var item in moved.Reverse())
        {
            if (Directory.Exists(item.Archived) && !Directory.Exists(item.Original))
            {
                Directory.Move(item.Archived, item.Original);
            }
        }
    }

    private async Task RefreshAsync()
    {
        if (refreshing)
        {
            return;
        }

        refreshing = true;
        var selectedIdentity = (DevicesList.SelectedItem as DeviceStatusView)?.IdentityKey;
        devices.Clear();
        try
        {
            if (!File.Exists(databasePath))
            {
                ShowEmpty("Todavía no existe un catálogo de supervisión.\nEl servicio creará uno en su primer ciclo.");
                return;
            }

            var statuses = await new CaptureIndex(databasePath).GetStatusesAsync();
            foreach (var status in statuses)
            {
                devices.Add(DeviceStatusView.FromStatus(status));
            }

            if (devices.Count == 0)
            {
                ShowEmpty("El catálogo no contiene unidades todavía.");
                return;
            }

            DevicesList.SelectedItem = devices.FirstOrDefault(device =>
                device.IdentityKey == selectedIdentity) ?? devices[0];
        }
        catch (Exception exception)
        {
            ShowEmpty($"No se pudo abrir el catálogo.\n{exception.Message}");
        }
        finally
        {
            refreshing = false;
        }
    }

    private async void DevicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceStatusView device)
        {
            return;
        }

        EmptyMessage.Visibility = Visibility.Collapsed;
        DetailsPanel.Visibility = Visibility.Visible;
        ModelText.Text = device.ModelName;
        IdentityText.Text = $"{device.Protocol} · {device.IdentityKey}";
        HealthText.Text = device.Health;
        LatestText.Text = device.LatestCapture;
        TemperatureText.Text = device.Temperature;
        HoursText.Text = device.PowerOnHours;
        LifeText.Text = device.RemainingLife;
        CapturesText.Text = device.CaptureCount.ToString();
        ReallocatedText.Text = device.Reallocated;
        PendingText.Text = device.Pending;
        DiagnosisText.Text = device.Diagnosis;
        ConfidenceText.Text = $"Confianza: {device.Confidence}";
        ReasonsText.Text = device.Reasons;
        LimitationsText.Text = device.Limitations;
        TrajectoryText.Text = device.Trajectory;
        RecommendationText.Text = device.Recommendation;
        await LoadTimelineAsync(device);
    }

    private async Task LoadTimelineAsync(DeviceStatusView device)
    {
        measurements.Clear();
        try
        {
            var entries = await new CaptureIndex(databasePath)
                .GetMeasurementsAsync(device.IdentityKey);
            if (DevicesList.SelectedItem is not DeviceStatusView selected ||
                selected.IdentityKey != device.IdentityKey)
            {
                return;
            }

            foreach (var entry in entries)
            {
                measurements.Add(MeasurementView.FromMeasurement(entry));
            }

            timelineEntries = entries;
            UpdateChart();
            await LoadIncidentsAsync(device);

            TimelineSummaryText.Text = entries.Count switch
            {
                0 => "Todavía no hay mediciones para esta unidad.",
                1 => "Primera medición registrada; la tendencia comenzará con la siguiente.",
                _ => $"{entries.Count} mediciones disponibles, de la más reciente a la más antigua."
            };
        }
        catch (Exception exception)
        {
            timelineEntries = [];
            UpdateChart();
            TimelineSummaryText.Text = $"No se pudo abrir la cronología: {exception.Message}";
        }
    }

    private async Task LoadIncidentsAsync(DeviceStatusView device)
    {
        incidents.Clear();
        InvestigationCard.Visibility = Visibility.Collapsed;
        try
        {
            var entries = await new CaptureIndex(databasePath)
                .GetIndicatorChangesAsync(device.IdentityKey);
            if (DevicesList.SelectedItem is not DeviceStatusView selected ||
                selected.IdentityKey != device.IdentityKey)
            {
                return;
            }

            foreach (var entry in BuildIndicatorChangeViews(entries))
            {
                incidents.Add(entry);
            }

            IncidentSummaryText.Text = entries.Count == 0
                ? "No se ha observado ningún cambio relevante en los indicadores disponibles."
                : $"{entries.Count} cambios documentados, con valores anteriores, actuales y estabilidad posterior.";
            if (incidents.Count > 0)
            {
                IncidentGrid.SelectedIndex = 0;
            }
        }
        catch (Exception exception)
        {
            IncidentSummaryText.Text = $"No se pudo abrir el historial: {exception.Message}";
        }
    }

    private void IncidentGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IncidentGrid.SelectedItem is not IndicatorChangeView change)
        {
            InvestigationCard.Visibility = Visibility.Collapsed;
            return;
        }

        InvestigationMetricText.Text = change.Metric;
        InvestigationStateText.Text = change.Status;
        InvestigationDetectedText.Text = change.Detected;
        InvestigationPreviousText.Text = change.Previous;
        InvestigationCurrentText.Text = change.Current;
        InvestigationDeltaText.Text = change.Delta;
        InvestigationTotalText.Text = change.TotalChange;
        InvestigationElapsedText.Text = change.SincePreviousChange;
        InvestigationStabilityText.Text = change.Stability;
        InvestigationRecommendationText.Text = change.Recommendation;
        InvestigationCard.Visibility = Visibility.Visible;
    }

    private static IReadOnlyList<IndicatorChangeView> BuildIndicatorChangeViews(
        IReadOnlyList<IndicatorChange> changes) =>
        IndicatorInvestigationBuilder.Build(changes)
            .Select(IndicatorChangeView.FromInvestigation)
            .ToArray();

    private void MetricSelector_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateChart();

    private void UpdateChart()
    {
        if (MetricSelector.SelectedItem is not MetricOption option)
        {
            return;
        }

        var samples = timelineEntries
            .Select(measurement => new
            {
                measurement.CapturedAtUtc,
                Value = option.SelectValue(measurement),
            })
            .Where(item => item.Value is not null)
            .Select(item => new ChartSample(item.CapturedAtUtc, item.Value!.Value))
            .ToArray();
        TimelineChart.ShowSeries(option.Name, option.Unit, samples);
    }

    private void ShowEmpty(string message)
    {
        DetailsPanel.Visibility = Visibility.Collapsed;
        EmptyMessage.Text = message;
        EmptyMessage.Visibility = Visibility.Visible;
    }

    private sealed record DeviceStatusView(
        string IdentityKey,
        string ModelName,
        string Protocol,
        long CaptureCount,
        string Summary,
        string Health,
        string LatestCapture,
        string Temperature,
        string PowerOnHours,
        string RemainingLife,
        string Reallocated,
        string Pending,
        string Diagnosis,
        string Confidence,
        string Reasons,
        string Limitations,
        string Trajectory,
        string Recommendation)
    {
        public static DeviceStatusView FromStatus(DeviceStatus status)
        {
            var isMissing = status.MonitoringState.Equals("Missing", StringComparison.OrdinalIgnoreCase);
            var severity = isMissing ? "No detectada" : status.HighestFindingSeverity switch
            {
                FindingSeverity.Critical => "Crítico",
                FindingSeverity.Warning => "Advertencia",
                FindingSeverity.Attention => "Atención",
                FindingSeverity.Information => "Informativo",
                _ => status.SmartPassed is false ? "SMART no aprobado" : "Sin incidencias"
            };

            _ = Enum.TryParse<AcquisitionOutcome>(
                status.AcquisitionOutcome,
                true,
                out var acquisitionOutcome);
            var assessment = DeviceHealthAssessmentEvaluator.Evaluate(new DeviceHealthSignals(
                status.SmartPassed,
                acquisitionOutcome,
                status.Protocol,
                status.CaptureCount,
                status.TemperatureCelsius,
                status.RemainingLifePercent,
                status.NvmeAvailableSparePercent,
                status.ReallocatedSectors,
                status.PendingSectors,
                status.NvmeMediaErrors,
                status.HighestFindingSeverity,
                status.HighestFindingMessage));
            var lastSeen = status.LastSeenUtc ?? status.LatestCaptureUtc;
            var diagnosis = isMissing ? "Unidad interna no detectada" : assessment.Diagnosis;
            var confidence = isMissing ? "Alta" : assessment.Confidence switch
            {
                AssessmentConfidence.High => "Alta",
                AssessmentConfidence.Partial => "Parcial",
                _ => "Limitada"
            };
            var reasons = isMissing
                ? $"• No apareció como unidad interna en el último ciclo.\n" +
                  $"• Última detección confirmada: {lastSeen.ToLocalTime():g}."
                : FormatItems(assessment.Reasons, "No hay motivos suficientes disponibles.");
            var limitations = isMissing
                ? $"• {status.MonitoringError ?? "No se pudo confirmar la presencia de la unidad."}"
                : FormatItems(assessment.Limitations, "Ninguna limitación relevante en esta medición.");
            var trajectory = isMissing
                ? "La trayectoria queda interrumpida hasta que la unidad vuelva a detectarse."
                : assessment.Trajectory;
            var recommendation = isMissing
                ? "Comprueba en Windows y en la BIOS/UEFI si la unidad sigue conectada y accesible."
                : assessment.Recommendation;

            return new DeviceStatusView(
                status.IdentityKey,
                status.ModelName ?? "Unidad sin nombre",
                status.Protocol ?? "Protocolo no disponible",
                status.CaptureCount,
                $"{status.Protocol ?? "Desconocido"} · {severity}",
                severity,
                status.LatestCaptureUtc.ToLocalTime().ToString("g"),
                status.TemperatureCelsius is int temperature ? $"{temperature} °C" : "No informado",
                status.PowerOnHours?.ToString("N0") ?? "No informado",
                status.RemainingLifePercent is int life ? $"{life} %" : "No informado",
                status.ReallocatedSectors?.ToString("N0") ?? "No informado por la unidad",
                status.PendingSectors?.ToString("N0") ?? "No informado por la unidad",
                diagnosis,
                confidence,
                reasons,
                limitations,
                trajectory,
                recommendation);
        }

        private static string FormatItems(IReadOnlyList<string> items, string emptyText) =>
            items.Count == 0
                ? emptyText
                : string.Join(Environment.NewLine, items.Select(item => $"• {item}"));
    }

    private sealed record MeasurementView(
        string CapturedAt,
        string Temperature,
        string Hours,
        string Life,
        string State)
    {
        public static MeasurementView FromMeasurement(DeviceMeasurement measurement) => new(
            measurement.CapturedAtUtc.ToLocalTime().ToString("g"),
            measurement.TemperatureCelsius is int temperature ? $"{temperature} °C" : "—",
            measurement.PowerOnHours?.ToString("N0") ?? "—",
            measurement.RemainingLifePercent is int life ? $"{life} %" : "—",
            measurement.SmartPassed switch
            {
                false => "SMART fallido",
                true when measurement.AcquisitionOutcome.Equals("Complete", StringComparison.OrdinalIgnoreCase) =>
                    "Completa",
                true => "Parcial",
                _ => "No informado"
            });
    }

    private sealed record MetricOption(
        string Name,
        string Unit,
        Func<DeviceMeasurement, double?> SelectValue);

    private sealed record IndicatorChangeView(
        DateTimeOffset ChangedAtUtc,
        string ChangedAt,
        string Metric,
        string Previous,
        string Current,
        string Delta,
        string Stability,
        string Status,
        string Detected,
        string TotalChange,
        string SincePreviousChange,
        string Recommendation)
    {
        public static IndicatorChangeView FromInvestigation(
            IndicatorInvestigation investigation) => new(
            investigation.Change.ChangedAtUtc,
            investigation.Change.ChangedAtUtc.ToLocalTime().ToString("g"),
            investigation.Change.Metric,
            investigation.Change.PreviousValue is long previous
                ? FormatValue(previous, investigation.Change.Unit)
                : "Primera observación",
            FormatValue(investigation.Change.CurrentValue, investigation.Change.Unit),
            investigation.Change.Delta is long delta
                ? FormatSignedValue(delta, investigation.Change.Unit)
                : "—",
            FormatStability(investigation.Change),
            FormatState(investigation.State),
            $"Detectada: {investigation.Change.ChangedAtUtc.ToLocalTime():g} · " +
            $"Último cambio: {FormatAgo(investigation.Change.ChangedAtUtc)}",
            $"{FormatValue(investigation.BaselineValue, investigation.Change.Unit)} → " +
            $"{FormatValue(investigation.Change.CurrentValue, investigation.Change.Unit)} " +
            $"({FormatSignedValue(investigation.TotalDelta, investigation.Change.Unit)})",
            investigation.PreviousChangeAtUtc is DateTimeOffset previousChange
                ? FormatDuration(investigation.Change.ChangedAtUtc - previousChange)
                : "Primer cambio registrado",
            investigation.Recommendation);

        private static string FormatState(IndicatorConditionState state) => state switch
        {
            IndicatorConditionState.InitialObservation => "Antecedente detectado",
            IndicatorConditionState.RecentChange => "Cambio reciente",
            IndicatorConditionState.StableHistory => "Antecedente estable",
            IndicatorConditionState.DegradationResumed => "Degradación reanudada",
            IndicatorConditionState.ImprovementObserved => "Mejora observada",
            _ => state.ToString(),
        };

        private static string FormatValue(long value, string unit) =>
            $"{value:N0} {unit}".TrimEnd();

        private static string FormatSignedValue(long value, string unit) =>
            $"{value:+#;-#;0} {unit}".TrimEnd();

        private static string FormatStability(IndicatorChange change)
        {
            var elapsed = change.StableDuration.TotalDays >= 1
                ? $"{Math.Floor(change.StableDuration.TotalDays):N0} días"
                : $"{Math.Max(Math.Floor(change.StableDuration.TotalHours), 0):N0} horas";
            return change.IsCurrent
                ? $"Estable durante {elapsed} y {change.StableMeasurements} mediciones posteriores"
                : $"Se mantuvo {elapsed} antes del siguiente cambio";
        }

        private static string FormatAgo(DateTimeOffset timestamp)
        {
            var elapsed = DateTimeOffset.Now - timestamp.ToLocalTime();
            return elapsed.TotalDays >= 1
                ? $"hace {Math.Floor(elapsed.TotalDays):N0} días"
                : elapsed.TotalHours >= 1
                    ? $"hace {Math.Floor(elapsed.TotalHours):N0} horas"
                    : "hace menos de una hora";
        }

        private static string FormatDuration(TimeSpan duration) =>
            duration.TotalDays >= 1
                ? $"{Math.Floor(duration.TotalDays):N0} días"
                : $"{Math.Max(Math.Floor(duration.TotalHours), 0):N0} horas";
    }
}
