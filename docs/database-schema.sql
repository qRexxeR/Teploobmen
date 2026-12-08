-- SQLite schema used by CalculationStore. Created automatically on first access.
-- Database: Teploobmen/App_Data/calculations.db. SavedAt/AppliedAt are UTC ISO8601.
PRAGMA journal_mode = WAL;
PRAGMA busy_timeout = 15000;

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

-- Applied together with all legacy rows in one transaction, even if no legacy file exists.
-- legacy-json-v1 prevents reimporting deleted variants from the preserved JSON file.
CREATE TABLE IF NOT EXISTS MigrationHistory (
    Key TEXT NOT NULL PRIMARY KEY,
    AppliedAt TEXT NOT NULL
);
