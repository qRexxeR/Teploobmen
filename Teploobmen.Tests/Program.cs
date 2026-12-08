using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Data.Sqlite;
using Teploobmen.Models;
using Teploobmen.Services;

var calculator = new HeatExchangeCalculator();
var tests = new (string Name, Action Run)[]
{
    ("Variant 16 reference values", () =>
    {
        var r = calculator.Calculate(new());
        Near(r.MaterialOutletTemperature, 691.1148593801612, 1e-9);
        Near(r.GasOutletTemperature, 65.07266055244398, 1e-9);
        Near(r.HeatFlowKw, 1709.4034931908904, 1e-9);
        Near(r.EnergyBalanceResidual, 0, 1e-6);
        Require(r.Points.Count == 13, "Expected 13 table points");
        Boundaries(r);
    }),
    ("Cooling reverses signed heat flow", () =>
    {
        var r = calculator.Calculate(new() { MaterialInletTemperature = 700, GasInletTemperature = 0 });
        Near(r.MaterialOutletTemperature, 700 - 691.1148593801612, 1e-9);
        Near(r.GasOutletTemperature, 700 - 65.07266055244398, 1e-9);
        Require(r.HeatFlowKw < 0, "Cooling must have negative heat flow");
        Require(r.Points.All(p => p.DeltaTemperature <= 0), "Gas must stay colder");
        Boundaries(r);
    }),
    ("Equal capacity rates and both neighboring limits", () =>
    {
        // Both capacity rates use exactly the same floating-point operations: pi * 1000.
        var input = new HeatExchangeInput { Diameter = 2, GasVelocity = 1, GasHeatCapacity = 1,
            MaterialFlow = Math.PI, MaterialHeatCapacity = 1, HeatTransferCoefficient = 1000, Height = 2 };
        var r = calculator.Calculate(input);
        Near(r.CapacityRatio, 1, 1e-15);
        var expected = 700 * r.TotalRelativeHeight / (1 + r.TotalRelativeHeight);
        Near(r.MaterialOutletTemperature, expected, 1e-9);
        foreach (var factor in new[] { 1 - 1e-12, 1 + 1e-12 })
        {
            input.MaterialFlow = Math.PI * factor;
            var near = calculator.Calculate(input);
            Near(near.MaterialOutletTemperature, expected, 1e-6);
            Near(near.EnergyBalanceResidual, 0, 1e-6);
            Boundaries(near);
        }
    }),
    ("Equal inlet temperatures produce no heat flow", () =>
    {
        var r = calculator.Calculate(new() { MaterialInletTemperature = 100, GasInletTemperature = 100 });
        Require(r.Points.All(p => p.MaterialTemperature == 100 && p.GasTemperature == 100), "Uniform field required");
        Near(r.HeatFlowKw, 0, 0); Near(r.Effectiveness, 0, 0);
    }),
    ("Non-dividing and oversized mesh steps include exact endpoint", () =>
    {
        foreach (var step in new[] { 0.7, 10.0, 0.003 })
        {
            var r = calculator.Calculate(new() { Step = step });
            Near(r.Points[^1].Height, 6, 0);
            Require(r.Points.Select(p => p.Height).Distinct().Count() == r.Points.Count, "Duplicate mesh heights");
            Require(r.Points.Count <= 2001, "Point limit exceeded");
            Boundaries(r);
        }
    }),
    ("Invalid, nonfinite and oversized meshes rejected", () =>
    {
        foreach (var property in typeof(HeatExchangeInput).GetProperties().Where(p => p.PropertyType == typeof(double)))
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var input = new HeatExchangeInput(); property.SetValue(input, value);
            Reject(input);
        }
        foreach (var input in new HeatExchangeInput[]
        {
            new() { Height = 0 }, new() { Diameter = -1 }, new() { Step = 0 },
            new() { GasVelocity = 0 }, new() { GasHeatCapacity = 0 }, new() { MaterialFlow = 0 },
            new() { MaterialHeatCapacity = 0 }, new() { HeatTransferCoefficient = 0 },
            new() { Step = 0.00001 }, new() { GasInletTemperature = -300 }
        }) Reject(input);
    }),
    ("Large transfer exponent remains finite for m greater than one", () =>
    {
        var r = calculator.Calculate(new() { MaterialFlow = 3, HeatTransferCoefficient = 1e12 });
        Require(r.CapacityRatio > 1, "Expected m > 1");
        Require(r.Points.All(p => double.IsFinite(p.MaterialTemperature) && double.IsFinite(p.GasTemperature)), "Nonfinite temperature");
        Require(r.MaterialOutletTemperature < 700, "Capacity-limited outlet must stay below 700");
        Near(r.EnergyBalanceResidual, 0, 1e-5);
        Boundaries(r);
    }),
    ("Very weak heat transfer remains stable near m equals one", () =>
    {
        var input = new HeatExchangeInput { Diameter = 2, GasVelocity = 1 / Math.PI, GasHeatCapacity = 1,
            MaterialFlow = 1 + 1e-12, MaterialHeatCapacity = 1, HeatTransferCoefficient = 1e-9 };
        var r = calculator.Calculate(input);
        Require(r.Points.All(p => double.IsFinite(p.DeltaTemperature)), "Nonfinite weak-transfer field");
        Require(r.MaterialOutletTemperature >= 0 && r.MaterialOutletTemperature < 1e-6, "Weak-transfer material outlet");
        Boundaries(r);
    }),
    ("SQLite persists typed input, quoted names, parallel writes and deletion", () => StoragePersistence().GetAwaiter().GetResult()),
    ("Legacy JSON imports once, preserves identities and never resurrects deleted variants", () => LegacyMigration().GetAwaiter().GetResult()),
    ("Invalid legacy JSON is reported without changing the original file", () => CorruptLegacyJson().GetAwaiter().GetResult()),
    ("Corrupt SQLite database is reported without replacing existing bytes", () => CorruptDatabase().GetAwaiter().GetResult())
};

var failed = 0;
foreach (var test in tests)
{
    try { test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL {test.Name}: {ex.Message}"); }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} tests passed.");
return failed == 0 ? 0 : 1;

void Reject(HeatExchangeInput input)
{
    try { calculator.Calculate(input); }
    catch (ValidationException) { return; }
    throw new Exception("Invalid input was accepted");
}
static void Boundaries(HeatExchangeResult r)
{
    Near(r.Points[0].MaterialTemperature, r.Input.MaterialInletTemperature, 0);
    Near(r.Points[^1].GasTemperature, r.Input.GasInletTemperature, 0);
    var min = Math.Min(r.Input.MaterialInletTemperature, r.Input.GasInletTemperature);
    var max = Math.Max(r.Input.MaterialInletTemperature, r.Input.GasInletTemperature);
    Require(r.Points.All(p => p.MaterialTemperature >= min - 1e-9 && p.MaterialTemperature <= max + 1e-9 &&
        p.GasTemperature >= min - 1e-9 && p.GasTemperature <= max + 1e-9), "Temperature outside inlet bounds");
}
static void Near(double actual, double expected, double tolerance)
{
    if (!double.IsFinite(actual) || Math.Abs(actual - expected) > tolerance)
        throw new Exception($"Expected {expected:G17}, actual {actual:G17}, tolerance {tolerance}");
}
static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task StoragePersistence()
{
    var directory = TestDirectory();
    try
    {
        var environment = new TestEnvironment(directory);
        var store = new CalculationStore(environment);
        var input = DistinctInput();
        var saved = await store.SaveAsync("  Variant 16  ", input);
        Require(saved.Name == "Variant 16", "Saved name must be trimmed");
        Require(saved.Id != Guid.Empty, "Saved ID must not be empty");
        var database = Path.Combine(directory, "App_Data", "calculations.db");
        Require(File.Exists(database), "SQLite database file must exist after save");
        Require(!File.Exists(Path.Combine(directory, "App_Data", "calculations.json")),
            "A new installation must not save its variants in JSON");
        var restarted = new CalculationStore(environment);
        var restored = await restarted.GetAsync(saved.Id);
        Require(restored != null, "A new store instance must read persisted input");
        EqualInput(restored!.Input, input);
        Require(restored.SavedAt.UtcDateTime.Ticks == saved.SavedAt.UtcDateTime.Ticks,
            "A persisted timestamp must preserve the original instant exactly");

        // Inspect the actual relational record through an independent connection.
        await using (var connection = OpenDatabase(database))
        {
            using var schema = connection.CreateCommand();
            schema.CommandText = "PRAGMA table_info(Calculations);";
            using var reader = schema.ExecuteReader();
            var columnTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) columnTypes.Add(reader.GetString(1), reader.GetString(2));
            foreach (var property in InputProperties())
                Require(columnTypes.TryGetValue(property.Name, out var type) && type.Equals("REAL", StringComparison.OrdinalIgnoreCase),
                    $"{property.Name} must have its own REAL column");
            reader.Close();
            using var record = connection.CreateCommand();
            record.CommandText = "SELECT " + string.Join(",", InputProperties().Select(p => p.Name)) +
                " FROM Calculations WHERE Id = $id;";
            record.Parameters.AddWithValue("$id", saved.Id.ToString());
            using var values = record.ExecuteReader();
            Require(values.Read(), "Saved relational record must exist");
            var index = 0;
            foreach (var property in InputProperties())
                Near(values.GetDouble(index++), (double)property.GetValue(input)!, 1e-12);
        }

        const string quotedName = "Variant '; DROP TABLE Calculations; -- Окатыши";
        var quoted = await restarted.SaveAsync(quotedName, new());
        Require((await store.GetAsync(quoted.Id))?.Name == quotedName,
            "A quoted name must roundtrip literally without changing the SQL command");

        var secondStore = new CalculationStore(environment);
        // Task.Run makes operations genuinely overlap even when SQLite async methods complete synchronously.
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() =>
            (i % 2 == 0 ? store : secondStore).SaveAsync($"Parallel {i}",
                new HeatExchangeInput { Height = i + 1.25, MaterialFlow = 1 + i / 100.0, Step = 0.25 }))));
        var afterWrites = await new CalculationStore(environment).ListAsync();
        Require(afterWrites.Count == 26, "Two independent store instances must not lose concurrent saves");
        Require(afterWrites.Select(x => x.Id).Distinct().Count() == 26, "Saved IDs must be unique");
        foreach (var item in concurrent)
        {
            var found = afterWrites.Single(x => x.Id == item.Id);
            EqualInput(found.Input, item.Input);
        }
        Require(await store.DeleteAsync(saved.Id), "Existing variant should be deleted");
        Require(!await store.DeleteAsync(saved.Id), "Deleting an absent variant should return false");
        var afterDelete = new CalculationStore(environment);
        Require(await afterDelete.GetAsync(saved.Id) == null, "Deletion must survive restart");
        Require((await afterDelete.ListAsync()).Count == 25, "Deletion must leave other variants intact");
        await using var reopened = OpenDatabase(database);
        using var count = reopened.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM Calculations;";
        Require((long)count.ExecuteScalar()! == 25, "A fresh SQLite connection must see the committed deletion");
    }
    finally { DeleteTestDirectory(directory); }
}

static async Task LegacyMigration()
{
    var directory = TestDirectory();
    try
    {
        var environment = new TestEnvironment(directory);
        var dataDirectory = Path.Combine(directory, "App_Data");
        Directory.CreateDirectory(dataDirectory);
        var file = Path.Combine(dataDirectory, "calculations.json");
        var old = new[]
        {
            new SavedCalculation(Guid.Parse("58697d50-72bf-411f-ac0a-134f63194e49"), "Legacy 16",
                new DateTimeOffset(2026, 11, 3, 17, 0, 0, TimeSpan.FromHours(5)), DistinctInput()),
            new SavedCalculation(Guid.Parse("85c487f7-b393-487c-9489-c2e09d6f3ba6"), "Legacy second",
                new DateTimeOffset(2026, 11, 4, 10, 30, 15, TimeSpan.Zero), new HeatExchangeInput())
        };
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(old, new JsonSerializerOptions { WriteIndented = true }));
        var originalBytes = await File.ReadAllBytesAsync(file);
        var store = new CalculationStore(environment);
        var imported = await store.ListAsync();
        Require(imported.Count == old.Length, "All legacy records must be imported");
        foreach (var item in old)
        {
            var found = imported.Single(x => x.Id == item.Id);
            Require(found.Name == item.Name, "Migration must preserve the name");
            Require(found.SavedAt.UtcDateTime.Ticks == item.SavedAt.UtcDateTime.Ticks, "Migration must preserve the instant");
            EqualInput(found.Input, item.Input);
        }
        Require(originalBytes.SequenceEqual(await File.ReadAllBytesAsync(file)), "Migration must not rewrite legacy JSON");
        Require(await store.DeleteAsync(old[0].Id), "An imported variant must be deletable");
        var restarted = new CalculationStore(environment);
        var remaining = await restarted.ListAsync();
        Require(remaining.Count == 1 && remaining.All(x => x.Id != old[0].Id),
            "The existing legacy file must not resurrect a deleted variant on restart");
        await restarted.SaveAsync("New SQLite variant", new());
        Require((await new CalculationStore(environment).ListAsync()).Count == 2, "Migration must not duplicate records");
        Require(originalBytes.SequenceEqual(await File.ReadAllBytesAsync(file)), "Original JSON must still exist unchanged");
        await using var connection = OpenDatabase(Path.Combine(dataDirectory, "calculations.db"));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM MigrationHistory WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", "legacy-json-v1");
        Require((long)command.ExecuteScalar()! == 1, "A durable migration marker must exist exactly once");
    }
    finally { DeleteTestDirectory(directory); }
}

static async Task CorruptLegacyJson()
{
    var directory = TestDirectory();
    try
    {
        var dataDirectory = Path.Combine(directory, "App_Data");
        Directory.CreateDirectory(dataDirectory);
        var file = Path.Combine(dataDirectory, "calculations.json");
        const string damaged = "{broken-json-with-existing-user-data";
        await File.WriteAllTextAsync(file, damaged);
        var store = new CalculationStore(new TestEnvironment(directory));
        try { await store.ListAsync(); throw new Exception("Corrupt JSON was accepted during read"); }
        catch (JsonException) { }
        try { await store.SaveAsync("Must not overwrite", new()); throw new Exception("Corrupt JSON was overwritten during save"); }
        catch (JsonException) { }
        Require(await File.ReadAllTextAsync(file) == damaged, "Existing corrupt file must remain unchanged");
        var database = Path.Combine(dataDirectory, "calculations.db");
        if (File.Exists(database))
        {
            await using var connection = OpenDatabase(database);
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'MigrationHistory';";
            if ((long)query.ExecuteScalar()! != 0)
            {
                query.CommandText = "SELECT COUNT(*) FROM MigrationHistory WHERE Key = 'legacy-json-v1';";
                Require((long)query.ExecuteScalar()! == 0, "A failed import must not record a successful migration");
            }
        }
    }
    finally { DeleteTestDirectory(directory); }
}

static async Task CorruptDatabase()
{
    var directory = TestDirectory();
    try
    {
        var dataDirectory = Path.Combine(directory, "App_Data");
        Directory.CreateDirectory(dataDirectory);
        var database = Path.Combine(dataDirectory, "calculations.db");
        var damaged = "not-a-sqlite-database-with-existing-data"u8.ToArray();
        await File.WriteAllBytesAsync(database, damaged);
        var store = new CalculationStore(new TestEnvironment(directory));
        try { await store.ListAsync(); throw new Exception("Corrupt database was accepted during read"); }
        catch (SqliteException) { }
        try { await store.SaveAsync("Must not overwrite", new()); throw new Exception("Corrupt database was overwritten during save"); }
        catch (SqliteException) { }
        Require(damaged.SequenceEqual(await File.ReadAllBytesAsync(database)), "Corrupt database bytes must remain unchanged");
    }
    finally { DeleteTestDirectory(directory); }
}

static HeatExchangeInput DistinctInput() => new()
{
    Height = 7.5, MaterialInletTemperature = 15, GasInletTemperature = 725,
    GasVelocity = 0.88, GasHeatCapacity = 1.1, MaterialFlow = 1.82,
    MaterialHeatCapacity = 1.41, HeatTransferCoefficient = 2300, Diameter = 2.2, Step = 0.3
};

static IEnumerable<System.Reflection.PropertyInfo> InputProperties() =>
    typeof(HeatExchangeInput).GetProperties().Where(p => p.PropertyType == typeof(double));

static void EqualInput(HeatExchangeInput actual, HeatExchangeInput expected)
{
    foreach (var property in InputProperties())
        Near((double)property.GetValue(actual)!, (double)property.GetValue(expected)!, 1e-12);
}

static SqliteConnection OpenDatabase(string path)
{
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    connection.Open();
    return connection;
}

static string TestDirectory()
{
    var directory = Path.Combine(Path.GetTempPath(), "TeploobmenSelfTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    return directory;
}

static void DeleteTestDirectory(string directory)
{
    SqliteConnection.ClearAllPools();
    var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TeploobmenSelfTests")) + Path.DirectorySeparatorChar;
    var resolved = Path.GetFullPath(directory);
    if (!resolved.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Refusing to remove a directory outside this test's workspace.");
    Directory.Delete(resolved, recursive: true);
}

sealed class TestEnvironment(string contentRootPath) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Teploobmen.Tests";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = contentRootPath;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = contentRootPath;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
