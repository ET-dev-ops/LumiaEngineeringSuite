using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Data;

/// <summary>
/// SQLite-backed store for WMBE project metadata: settings, imported image records and build
/// history. The database lives under %LOCALAPPDATA%\Windows11MobileBuildEngine.
/// </summary>
public sealed class WmbeDatabase
{
    private readonly string _connectionString;
    private readonly IActivityLog _log;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public string DatabasePath { get; }

    public WmbeDatabase(string databasePath, IActivityLog log)
    {
        DatabasePath = databasePath;
        _log = log;
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
    }

    public void Initialize()
    {
        using var cn = Open();
        Exec(cn, """
            CREATE TABLE IF NOT EXISTS Settings (
                Key   TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ImportedImages (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                SourcePath    TEXT NOT NULL,
                Kind          TEXT NOT NULL,
                SizeBytes     INTEGER NOT NULL,
                EditionCount  INTEGER NOT NULL,
                HasArm64      INTEGER NOT NULL,
                ImportedAt    TEXT NOT NULL,
                EditionsJson  TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS BuildHistory (
                BuildNumber    INTEGER PRIMARY KEY,
                WindowsVersion TEXT,
                Architecture   TEXT,
                Profile        TEXT,
                DeviceProfile  TEXT,
                BuildDate      TEXT NOT NULL,
                Status         TEXT NOT NULL,
                WorkingImage   TEXT,
                Validation     TEXT,
                RecordJson     TEXT NOT NULL
            );
            """);
        _log.Info("Database", $"SQLite initialized at {DatabasePath}");
    }

    // ---- Settings ----

    public string? GetSetting(string key)
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string value)
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Settings (Key, Value) VALUES ($k, $v)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    // ---- Imported images ----

    public int AddImportedImage(WindowsImageInfo image)
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ImportedImages (SourcePath, Kind, SizeBytes, EditionCount, HasArm64, ImportedAt, EditionsJson)
            VALUES ($p, $k, $s, $e, $a, $t, $j);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$p", image.SourcePath);
        cmd.Parameters.AddWithValue("$k", image.Kind.ToString());
        cmd.Parameters.AddWithValue("$s", image.SourceSizeBytes);
        cmd.Parameters.AddWithValue("$e", image.Editions.Count);
        cmd.Parameters.AddWithValue("$a", image.HasArm64Edition ? 1 : 0);
        cmd.Parameters.AddWithValue("$t", image.ImportedAt.ToString("o"));
        cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(image.Editions, Json));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public IReadOnlyList<ImportedImageRow> GetImportedImages()
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT Id, SourcePath, Kind, SizeBytes, EditionCount, HasArm64, ImportedAt FROM ImportedImages ORDER BY Id DESC";
        using var r = cmd.ExecuteReader();
        var rows = new List<ImportedImageRow>();
        while (r.Read())
        {
            rows.Add(new ImportedImageRow(
                r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt64(3),
                r.GetInt32(4), r.GetInt32(5) == 1,
                DateTimeOffset.TryParse(r.GetString(6), out var d) ? d : DateTimeOffset.MinValue));
        }
        return rows;
    }

    // ---- Build history ----

    public void AddBuildRecord(BuildRecord record)
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO BuildHistory (BuildNumber, WindowsVersion, Architecture, Profile, DeviceProfile, BuildDate, Status, WorkingImage, Validation, RecordJson)
            VALUES ($n, $v, $a, $p, $d, $t, $s, $w, $val, $j)
            ON CONFLICT(BuildNumber) DO UPDATE SET
                Status=excluded.Status, Validation=excluded.Validation, RecordJson=excluded.RecordJson, WorkingImage=excluded.WorkingImage;
            """;
        cmd.Parameters.AddWithValue("$n", record.BuildNumber);
        cmd.Parameters.AddWithValue("$v", record.WindowsVersion);
        cmd.Parameters.AddWithValue("$a", record.Architecture.ToString());
        cmd.Parameters.AddWithValue("$p", record.Profile.ToString());
        cmd.Parameters.AddWithValue("$d", record.DeviceProfileId);
        cmd.Parameters.AddWithValue("$t", record.BuildDate.ToString("o"));
        cmd.Parameters.AddWithValue("$s", record.Status.ToString());
        cmd.Parameters.AddWithValue("$w", (object?)record.WorkingImagePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$val", record.ValidationResults);
        cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(record, Json));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Rewrites stored build-history paths from an old workspace prefix to a new one (used after a
    /// workspace relocation so build records still point at the moved files). Build history itself is
    /// preserved — only the path prefixes change. Returns the number of records updated.
    /// </summary>
    public int RewriteWorkspacePaths(string oldPrefix, string newPrefix)
    {
        if (string.IsNullOrWhiteSpace(oldPrefix) || string.IsNullOrWhiteSpace(newPrefix)) return 0;
        oldPrefix = oldPrefix.TrimEnd('\\', '/');
        newPrefix = newPrefix.TrimEnd('\\', '/');
        if (string.Equals(oldPrefix, newPrefix, StringComparison.OrdinalIgnoreCase)) return 0;

        var records = GetBuildHistory();
        var updated = 0;
        using var cn = Open();
        using var tx = cn.BeginTransaction();
        foreach (var rec in records)
        {
            var changed = false;
            if (!string.IsNullOrEmpty(rec.WorkingImagePath) &&
                rec.WorkingImagePath!.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                rec.WorkingImagePath = newPrefix + rec.WorkingImagePath[oldPrefix.Length..];
                changed = true;
            }
            if (!changed) continue;

            using var cmd = cn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE BuildHistory SET WorkingImage=$w, RecordJson=$j WHERE BuildNumber=$n";
            cmd.Parameters.AddWithValue("$w", (object?)rec.WorkingImagePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(rec, Json));
            cmd.Parameters.AddWithValue("$n", rec.BuildNumber);
            cmd.ExecuteNonQuery();
            updated++;
        }
        tx.Commit();
        if (updated > 0) _log.Info("Database", $"Rewrote workspace paths in {updated} build record(s): {oldPrefix} → {newPrefix}");
        return updated;
    }

    public IReadOnlyList<BuildRecord> GetBuildHistory()
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT RecordJson FROM BuildHistory ORDER BY BuildNumber DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<BuildRecord>();
        while (r.Read())
        {
            try
            {
                var rec = JsonSerializer.Deserialize<BuildRecord>(r.GetString(0), Json);
                if (rec is not null) list.Add(rec);
            }
            catch { /* skip corrupt row */ }
        }
        return list;
    }

    private SqliteConnection Open()
    {
        var cn = new SqliteConnection(_connectionString);
        cn.Open();
        return cn;
    }

    private static void Exec(SqliteConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

public sealed record ImportedImageRow(
    int Id, string SourcePath, string Kind, long SizeBytes, int EditionCount, bool HasArm64, DateTimeOffset ImportedAt);
