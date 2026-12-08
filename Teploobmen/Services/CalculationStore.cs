using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Teploobmen.Models;

namespace Teploobmen.Services;

/// <summary>
/// SQLite is the primary store. Legacy JSON is imported once, transactionally,
/// and retained unchanged. Each operation owns its connection and transaction.
/// </summary>
public sealed class CalculationStore
{
    private const string MigrationKey = "legacy-json-v1";
    private const string Columns = "Id, Name, SavedAt, Height, MaterialInletTemperature, " +
        "GasInletTemperature, GasVelocity, GasHeatCapacity, MaterialFlow, " +
        "MaterialHeatCapacity, HeatTransferCoefficient, Diameter, Step";
    private const string InsertSql = "INSERT INTO Calculations (" + Columns + ") VALUES " +
        "($id, $name, $savedAt, $height, $materialTemperature, $gasTemperature, $gasVelocity, " +
        "$gasCapacity, $materialFlow, $materialCapacity, $coefficient, $diameter, $step);";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS Calculations (
            Id TEXT NOT NULL PRIMARY KEY,
            Name TEXT NOT NULL CHECK (length(Name) BETWEEN 1 AND 100),
            SavedAt TEXT NOT NULL,
            Height REAL NOT NULL CHECK (Height > 0),
            MaterialInletTemperature REAL NOT NULL CHECK (MaterialInletTemperature >= -273.15),
            GasInletTemperature REAL NOT NULL CHECK (GasInletTemperature >= -273.15),
            GasVelocity REAL NOT NULL CHECK (GasVelocity > 0),
            GasHeatCapacity REAL NOT NULL CHECK (GasHeatCapacity > 0),
            MaterialFlow REAL NOT NULL CHECK (MaterialFlow > 0),
            MaterialHeatCapacity REAL NOT NULL CHECK (MaterialHeatCapacity > 0),
            HeatTransferCoefficient REAL NOT NULL CHECK (HeatTransferCoefficient > 0),
            Diameter REAL NOT NULL CHECK (Diameter > 0),
            Step REAL NOT NULL CHECK (Step > 0)
        );
        CREATE INDEX IF NOT EXISTS IX_Calculations_SavedAt ON Calculations (SavedAt DESC);
        CREATE TABLE IF NOT EXISTS MigrationHistory (
            Key TEXT NOT NULL PRIMARY KEY,
            AppliedAt TEXT NOT NULL
        );
        """;

    private readonly string directory;
    private readonly string legacyPath;
    private readonly string connectionString;
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private volatile bool initialized;

    public CalculationStore(IWebHostEnvironment environment)
    {
        directory = Path.Combine(environment.ContentRootPath, "App_Data");
        legacyPath = Path.Combine(directory, "calculations.json");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "calculations.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 15,
            // Disposing a connection releases all file handles, including in tests.
            Pooling = false
        }.ToString();
    }

    public async Task<IReadOnlyList<SavedCalculation>> ListAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenConnectionAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT " + Columns + " FROM Calculations ORDER BY SavedAt DESC, Id DESC;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<SavedCalculation>();
        while (await reader.ReadAsync(ct)) items.Add(ReadRecord(reader));
        return items.AsReadOnly();
    }

    public async Task<SavedCalculation?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenConnectionAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT " + Columns + " FROM Calculations WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadRecord(reader) : null;
    }

    public async Task<SavedCalculation> SaveAsync(string name, HeatExchangeInput input, CancellationToken ct = default)
    {
        var normalizedName = ValidateInput(name, input);
        await EnsureInitializedAsync(ct);
        var item = new SavedCalculation(Guid.NewGuid(), normalizedName, DateTimeOffset.UtcNow, CopyInput(input));
        await using var connection = await OpenConnectionAsync(ct);
        using var transaction = connection.BeginTransaction(deferred: false);
        await InsertAsync(connection, transaction, item, ct);
        await transaction.CommitAsync(ct);
        return item;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var connection = await OpenConnectionAsync(ct);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Calculations WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        var removed = await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return removed != 0;
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (initialized) return;
        await initializationGate.WaitAsync(ct);
        try
        {
            if (initialized) return;
            Directory.CreateDirectory(directory);
            await using var connection = await OpenConnectionAsync(ct);
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode = WAL;";
                await pragma.ExecuteNonQueryAsync(ct);
            }

            // IMMEDIATE serializes initialization across separate store instances/processes.
            using var transaction = connection.BeginTransaction(deferred: false);
            using (var schema = connection.CreateCommand())
            {
                schema.Transaction = transaction;
                schema.CommandText = SchemaSql;
                await schema.ExecuteNonQueryAsync(ct);
            }
            using var marker = connection.CreateCommand();
            marker.Transaction = transaction;
            marker.CommandText = "SELECT COUNT(*) FROM MigrationHistory WHERE Key = $key;";
            marker.Parameters.AddWithValue("$key", MigrationKey);
            var applied = Convert.ToInt64(await marker.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0;
            if (!applied)
            {
                if (File.Exists(legacyPath))
                {
                    var json = await File.ReadAllTextAsync(legacyPath, ct);
                    var legacy = JsonSerializer.Deserialize<List<SavedCalculation>>(json)
                        ?? throw new JsonException("Не удалось перенести старые варианты: файл calculations.json не содержит список. Исходный файл сохранён.");
                    foreach (var entry in legacy)
                    {
                        try
                        {
                            if (entry is null || entry.Id == Guid.Empty || entry.SavedAt == default)
                                throw new ValidationException("У варианта отсутствуют корректный идентификатор или дата.");
                            var name = ValidateInput(entry.Name, entry.Input);
                            await InsertAsync(connection, transaction,
                                entry with { Name = name, SavedAt = entry.SavedAt.ToUniversalTime() }, ct);
                        }
                        catch (ValidationException ex)
                        {
                            throw new JsonException("Не удалось перенести старые варианты: недопустимые данные в calculations.json. Исходный файл сохранён.", ex);
                        }
                    }
                }
                using var recordMigration = connection.CreateCommand();
                recordMigration.Transaction = transaction;
                recordMigration.CommandText = "INSERT INTO MigrationHistory (Key, AppliedAt) VALUES ($key, $at);";
                recordMigration.Parameters.AddWithValue("$key", MigrationKey);
                recordMigration.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await recordMigration.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
            initialized = true;
        }
        finally { initializationGate.Release(); }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 15000; PRAGMA foreign_keys = ON;";
            await command.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static async Task InsertAsync(SqliteConnection connection, SqliteTransaction transaction,
        SavedCalculation item, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = InsertSql;
        command.Parameters.AddWithValue("$id", item.Id.ToString("D"));
        command.Parameters.AddWithValue("$name", item.Name);
        command.Parameters.AddWithValue("$savedAt", item.SavedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$height", item.Input.Height);
        command.Parameters.AddWithValue("$materialTemperature", item.Input.MaterialInletTemperature);
        command.Parameters.AddWithValue("$gasTemperature", item.Input.GasInletTemperature);
        command.Parameters.AddWithValue("$gasVelocity", item.Input.GasVelocity);
        command.Parameters.AddWithValue("$gasCapacity", item.Input.GasHeatCapacity);
        command.Parameters.AddWithValue("$materialFlow", item.Input.MaterialFlow);
        command.Parameters.AddWithValue("$materialCapacity", item.Input.MaterialHeatCapacity);
        command.Parameters.AddWithValue("$coefficient", item.Input.HeatTransferCoefficient);
        command.Parameters.AddWithValue("$diameter", item.Input.Diameter);
        command.Parameters.AddWithValue("$step", item.Input.Step);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static SavedCalculation ReadRecord(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), reader.GetString(1),
        DateTimeOffset.ParseExact(reader.GetString(2), "O", CultureInfo.InvariantCulture).ToUniversalTime(),
        new HeatExchangeInput
        {
            Height = reader.GetDouble(3), MaterialInletTemperature = reader.GetDouble(4),
            GasInletTemperature = reader.GetDouble(5), GasVelocity = reader.GetDouble(6),
            GasHeatCapacity = reader.GetDouble(7), MaterialFlow = reader.GetDouble(8),
            MaterialHeatCapacity = reader.GetDouble(9), HeatTransferCoefficient = reader.GetDouble(10),
            Diameter = reader.GetDouble(11), Step = reader.GetDouble(12)
        });

    private static string ValidateInput(string? name, HeatExchangeInput? input)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100)
            throw new ValidationException("Название варианта должно содержать от 1 до 100 символов.");
        if (input is null) throw new ValidationException("Исходные данные варианта отсутствуют.");
        Validator.ValidateObject(input, new ValidationContext(input), validateAllProperties: true);
        return name.Trim();
    }

    private static HeatExchangeInput CopyInput(HeatExchangeInput input) => new()
    {
        Height = input.Height, MaterialInletTemperature = input.MaterialInletTemperature,
        GasInletTemperature = input.GasInletTemperature, GasVelocity = input.GasVelocity,
        GasHeatCapacity = input.GasHeatCapacity, MaterialFlow = input.MaterialFlow,
        MaterialHeatCapacity = input.MaterialHeatCapacity, HeatTransferCoefficient = input.HeatTransferCoefficient,
        Diameter = input.Diameter, Step = input.Step
    };
}
