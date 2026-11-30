using HddChecker.Core.Acquisition;
using HddChecker.Core.Smartctl;
using HddChecker.Storage;

var scenario = args.FirstOrDefault()?.ToLowerInvariant() ?? "warning";
if (scenario is not ("attention" or "warning" or "critical" or "stable" or "resumed"))
{
    Console.Error.WriteLine("Uso: STHolmes.Simulator [attention|warning|critical|stable|resumed]");
    return 2;
}

var simulationRoot = Path.GetFullPath(Path.Combine(
    "artifacts",
    $"simulation-{scenario}-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}"));
var capturesRoot = Path.Combine(simulationRoot, "captures");
var databasePath = Path.Combine(simulationRoot, "data", "st-holmes.db");
var measurements = BuildScenario(scenario, DateTimeOffset.UtcNow);
for (var measurementIndex = 0; measurementIndex < measurements.Count; measurementIndex++)
{
    await WriteCaptureAsync(
        capturesRoot,
        scenario,
        measurements[measurementIndex],
        measurementIndex);
}
var catalog = await CaptureCatalog.LoadAsync(capturesRoot);
var index = new CaptureIndex(databasePath);
await index.SynchronizeAsync(catalog);
var queued = await index.QueueLatestNotificationsAsync();
var notifications = await index.GetNotificationHistoryAsync();

Console.WriteLine("Simulación aislada preparada");
Console.WriteLine("-----------------------------");
Console.WriteLine($"Escenario: {scenario}");
Console.WriteLine($"Carpeta: {simulationRoot}");
Console.WriteLine($"Unidades: {catalog.Devices.Count}");
Console.WriteLine($"Capturas: {catalog.Devices.Sum(device => device.Captures.Count)}");
Console.WriteLine($"Alertas nuevas: {queued}");
Console.WriteLine($"Incidencias históricas: {notifications.Count}");
Console.WriteLine();
Console.WriteLine("Esta simulación no contiene datos de discos reales.");
Console.WriteLine("Usa la carpeta indicada como --data-root para el agente y el panel.");
return 0;

static async Task WriteCaptureAsync(
    string capturesRoot,
    string scenario,
    SimulatedMeasurement measurement,
    int index)
{
    var smartPassed = measurement.SmartPassed ? "true" : "false";
    var json = $$"""
    {
      "device": { "name": "/dev/simulated", "type": "ata", "protocol": "ATA" },
      "model_name": "HDD CHECKER SIMULATED TEST DEVICE",
      "serial_number": "SIMULATION-{{scenario.ToUpperInvariant()}}-001",
      "user_capacity": { "bytes": 500000000000 },
      "smart_status": { "passed": {{smartPassed}} },
      "power_on_time": { "hours": {{100 + index}} },
      "temperature": { "current": {{30 + index}} },
      "ata_smart_attributes": {
        "table": [
          { "id": 5, "name": "Reallocated_Sector_Ct", "value": 100,
            "worst": 100, "thresh": 10, "raw": { "value": {{measurement.Reallocated}}, "string": "{{measurement.Reallocated}}" } },
          { "id": 197, "name": "Current_Pending_Sector", "value": 100,
            "worst": 100, "thresh": 0, "raw": { "value": {{measurement.Pending}}, "string": "{{measurement.Pending}}" } }
        ]
      }
    }
    """;
    var exitCode = measurement.SmartPassed ? 0 : 8;
    var command = new SmartctlCommandResult(
        "smartctl-simulator",
        ["--simulation", scenario],
        measurement.Timestamp,
        measurement.Timestamp.AddSeconds(1),
        exitCode,
        json,
        string.Empty);
    await new AcquisitionPackageWriter().WriteAsync(
        capturesRoot,
        command,
        SmartctlResultAssessment.FromExitCode(exitCode),
        SmartctlJsonParser.ParseSnapshot(json));
}

static IReadOnlyList<SimulatedMeasurement> BuildScenario(string scenario, DateTimeOffset now) => scenario switch
{
    "attention" =>
    [
        new(now.AddDays(-1), 0, 0, true),
        new(now, 1, 0, true),
    ],
    "warning" =>
    [
        new(now.AddDays(-1), 0, 0, true),
        new(now, 0, 2, true),
    ],
    "critical" =>
    [
        new(now.AddDays(-1), 0, 0, true),
        new(now, 0, 0, false),
    ],
    "stable" =>
    [
        new(now.AddDays(-21), 0, 0, true),
        new(now.AddDays(-14), 5, 0, true),
        new(now.AddDays(-7), 5, 0, true),
        new(now, 5, 0, true),
    ],
    "resumed" =>
    [
        new(now.AddDays(-28), 0, 0, true),
        new(now.AddDays(-21), 5, 0, true),
        new(now.AddDays(-7), 5, 0, true),
        new(now, 8, 0, true),
    ],
    _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
};

internal sealed record SimulatedMeasurement(
    DateTimeOffset Timestamp,
    long Reallocated,
    long Pending,
    bool SmartPassed);
