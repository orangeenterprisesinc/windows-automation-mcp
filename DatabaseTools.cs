using System.Collections.Concurrent;
using System.ComponentModel;
using System.Data;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Server;

namespace WindowsAutomationMCP;

[McpServerToolType]
public class DatabaseTools
{
    // Snapshots are keyed by a short ID returned to Claude.
    // Each snapshot is: table -> list of rows, where each row is column->value.
    private static readonly ConcurrentDictionary<string, TableSnapshot> Snapshots = new();

    // -------------------------------------------------------------------------
    // snapshot_table
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description(
        "Capture the current state of a SQL Server table. Returns a snapshotId to use with diff_table. " +
        "Call this BEFORE driving either the legacy app or the web app.")]
    public static async Task<string> snapshot_table(
        [Description("SQL Server connection string")] string connection_string,
        [Description("Table name, optionally schema-qualified (e.g. 'dbo.Employees')")] string table,
        [Description("Optional WHERE clause to limit the snapshot (without the word WHERE)")] string? where_clause = null)
    {
        var rows = await FetchRows(connection_string, table, where_clause);
        var id = Guid.NewGuid().ToString("N")[..8];
        Snapshots[id] = new TableSnapshot(table, rows);
        return JsonSerializer.Serialize(new { snapshotId = id, table, rowCount = rows.Count });
    }

    // -------------------------------------------------------------------------
    // diff_table
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description(
        "Compare the current state of a table against a previous snapshot. " +
        "Returns inserted, updated, and deleted rows so you can see exactly what the app wrote.")]
    public static async Task<string> diff_table(
        [Description("Snapshot ID returned by snapshot_table")] string snapshot_id,
        [Description("SQL Server connection string")] string connection_string,
        [Description("Optional WHERE clause used when the snapshot was taken, to limit the re-query")] string? where_clause = null)
    {
        if (!Snapshots.TryGetValue(snapshot_id, out var snapshot))
            throw new KeyNotFoundException($"Snapshot '{snapshot_id}' not found. Call snapshot_table first.");

        var currentRows = await FetchRows(connection_string, snapshot.Table, where_clause);
        var before = snapshot.Rows;

        // Key rows by their first column value (typically PK). Fall back to row index.
        var beforeKeyed = KeyRows(before);
        var currentKeyed = KeyRows(currentRows);

        var inserted = currentKeyed
            .Where(kvp => !beforeKeyed.ContainsKey(kvp.Key))
            .Select(kvp => kvp.Value)
            .ToList();

        var deleted = beforeKeyed
            .Where(kvp => !currentKeyed.ContainsKey(kvp.Key))
            .Select(kvp => kvp.Value)
            .ToList();

        var updated = currentKeyed
            .Where(kvp => beforeKeyed.TryGetValue(kvp.Key, out var old) && !RowsEqual(old, kvp.Value))
            .Select(kvp => new
            {
                key = kvp.Key,
                before = beforeKeyed[kvp.Key],
                after = kvp.Value,
                changedColumns = ChangedColumns(beforeKeyed[kvp.Key], kvp.Value)
            })
            .ToList();

        bool anyChanges = inserted.Count > 0 || deleted.Count > 0 || updated.Count > 0;

        return JsonSerializer.Serialize(new
        {
            table = snapshot.Table,
            snapshotId = snapshot_id,
            anyChanges,
            inserted,
            updated,
            deleted
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    // -------------------------------------------------------------------------
    // compare_diffs
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description(
        "Compare two diff results (one from legacy app, one from web app) and report any discrepancies. " +
        "Pass the raw JSON strings returned by diff_table for each app.")]
    public static string compare_diffs(
        [Description("JSON string returned by diff_table after running the legacy app")] string legacy_diff_json,
        [Description("JSON string returned by diff_table after running the web app")] string web_diff_json)
    {
        using var legacyDoc = JsonDocument.Parse(legacy_diff_json);
        using var webDoc = JsonDocument.Parse(web_diff_json);

        var legacyInserted = GetRows(legacyDoc.RootElement, "inserted");
        var webInserted = GetRows(webDoc.RootElement, "inserted");

        var legacyUpdated = GetChangedColumns(legacyDoc.RootElement, "updated");
        var webUpdated = GetChangedColumns(webDoc.RootElement, "updated");

        var sb = new StringBuilder();
        sb.AppendLine("=== Diff Comparison ===");

        // Compare inserted row counts
        if (legacyInserted.Count != webInserted.Count)
            sb.AppendLine($"[MISMATCH] Inserted row count: legacy={legacyInserted.Count}, web={webInserted.Count}");
        else
            sb.AppendLine($"[OK] Both apps inserted {legacyInserted.Count} row(s).");

        // Compare each inserted row column by column
        for (int i = 0; i < Math.Min(legacyInserted.Count, webInserted.Count); i++)
        {
            var legacyRow = legacyInserted[i];
            var webRow = webInserted[i];
            foreach (var col in legacyRow.Keys.Union(webRow.Keys))
            {
                var lv = legacyRow.GetValueOrDefault(col, "(missing)");
                var wv = webRow.GetValueOrDefault(col, "(missing)");
                if (lv != wv)
                    sb.AppendLine($"  [MISMATCH] Row {i + 1} column '{col}': legacy='{lv}' web='{wv}'");
            }
        }

        // Compare updated columns
        if (legacyUpdated.Count != webUpdated.Count)
            sb.AppendLine($"[MISMATCH] Updated row count: legacy={legacyUpdated.Count}, web={webUpdated.Count}");

        if (!sb.ToString().Contains("[MISMATCH]"))
            sb.AppendLine("[PASS] No discrepancies found between legacy and web app writes.");

        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // query_sql
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("Run a SELECT query and return results as JSON. Use for ad-hoc inspection.")]
    public static async Task<string> query_sql(
        [Description("SQL Server connection string")] string connection_string,
        [Description("SELECT statement to execute")] string sql)
    {
        var rows = new List<Dictionary<string, string?>>();
        await using var conn = new SqlConnection(connection_string);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, string?>();
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i)?.ToString();
            rows.Add(row);
        }
        return JsonSerializer.Serialize(new { rowCount = rows.Count, rows }, new JsonSerializerOptions { WriteIndented = true });
    }

    // -------------------------------------------------------------------------
    // execute_sql
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description(
        "Execute a non-query SQL statement (INSERT, UPDATE, DELETE). " +
        "Use for cleanup between test runs, e.g. deleting test records before re-running the web app.")]
    public static async Task<string> execute_sql(
        [Description("SQL Server connection string")] string connection_string,
        [Description("SQL statement to execute")] string sql)
    {
        await using var conn = new SqlConnection(connection_string);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        var affected = await cmd.ExecuteNonQueryAsync();
        return $"{affected} row(s) affected.";
    }

    // -------------------------------------------------------------------------
    // list_snapshots
    // -------------------------------------------------------------------------
    [McpServerTool]
    [Description("List all active table snapshots.")]
    public static string list_snapshots()
    {
        if (Snapshots.IsEmpty) return "No snapshots taken yet.";
        var entries = Snapshots.Select(kvp => new { id = kvp.Key, table = kvp.Value.Table, rowCount = kvp.Value.Rows.Count });
        return JsonSerializer.Serialize(entries);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static async Task<List<Dictionary<string, string?>>> FetchRows(
        string connectionString, string table, string? whereClause)
    {
        var rows = new List<Dictionary<string, string?>>();
        var sql = $"SELECT * FROM {table}" + (string.IsNullOrWhiteSpace(whereClause) ? "" : $" WHERE {whereClause}");

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, string?>();
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i)?.ToString();
            rows.Add(row);
        }
        return rows;
    }

    private static Dictionary<string, Dictionary<string, string?>> KeyRows(List<Dictionary<string, string?>> rows)
    {
        var result = new Dictionary<string, Dictionary<string, string?>>();
        for (int i = 0; i < rows.Count; i++)
        {
            // Use value of first column as key, fallback to row index
            var key = rows[i].Values.FirstOrDefault() ?? i.ToString();
            result[key] = rows[i];
        }
        return result;
    }

    private static bool RowsEqual(Dictionary<string, string?> a, Dictionary<string, string?> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out var bv) || bv != kvp.Value) return false;
        }
        return true;
    }

    private static List<string> ChangedColumns(Dictionary<string, string?> before, Dictionary<string, string?> after)
    {
        return before.Keys.Union(after.Keys)
            .Where(col => before.GetValueOrDefault(col) != after.GetValueOrDefault(col))
            .ToList();
    }

    private static List<Dictionary<string, string>> GetRows(JsonElement root, string property)
    {
        var result = new List<Dictionary<string, string>>();
        if (!root.TryGetProperty(property, out var arr)) return result;
        foreach (var item in arr.EnumerateArray())
        {
            var row = new Dictionary<string, string>();
            foreach (var prop in item.EnumerateObject())
                row[prop.Name] = prop.Value.ToString();
            result.Add(row);
        }
        return result;
    }

    private static List<Dictionary<string, string>> GetChangedColumns(JsonElement root, string property)
    {
        var result = new List<Dictionary<string, string>>();
        if (!root.TryGetProperty(property, out var arr)) return result;
        foreach (var item in arr.EnumerateArray())
            result.Add(new Dictionary<string, string> { ["key"] = item.TryGetProperty("key", out var k) ? k.ToString() : "" });
        return result;
    }

    private record TableSnapshot(string Table, List<Dictionary<string, string?>> Rows);
}
