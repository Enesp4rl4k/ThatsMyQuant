using System.Globalization;
using Microsoft.Data.Sqlite;
using ThatsMyQuant.Application.Strategy.EdgeLab;

namespace ThatsMyQuant.Infrastructure.Services;

/// <summary>
/// ONE-OFF cleanup for the duplicate venue-mirror rows in the <c>Trades</c> table written
/// before the 2026-12 mirror-identity fix (one OKX position record became 20-30 rows).
///
/// DRY-RUN BY DEFAULT: analysis opens the file read-only and changes nothing. Only with
/// <c>apply = true</c> (CLI: <c>--apply</c>) it first writes a timestamped backup copy
/// (SQLite online-backup API, WAL-safe) next to the database and then, in one transaction,
/// keeps one row per venue position record (same Symbol + EntryTime among rows with
/// ExecutionMode LIVE_OKX): the row with the latest ExitTime, carrying the known strategy tag
/// if the kept row only has "OkxLive". All other rows of the record are deleted.
/// Nothing in the worker calls this; it never runs automatically.
/// </summary>
public static class TradeMirrorDeduper
{
    public sealed record RowInfo(string Id, string Symbol, string EntryTime, string? ExitTime, string StrategyTag);

    public sealed record Totals(int Rows, decimal Gross, decimal Fees, decimal Funding)
    {
        public decimal Net => Gross - Fees + Funding;
    }

    public sealed record Report(
        Totals Before,
        Totals After,
        int PositionRecords,
        IReadOnlyList<RowInfo> RowsToDelete,
        IReadOnlyList<(RowInfo Keeper, string NewTag)> TagUpdates);

    private sealed record Row(string Id, string Symbol, string EntryRaw, DateTime Entry, string? ExitRaw,
        DateTime? Exit, string Tag, bool IsBuy, decimal EntryPrice, decimal ExitPrice, decimal Qty,
        decimal Fees, decimal Funding)
    {
        public RowInfo Info => new(Id, Symbol, EntryRaw, ExitRaw, Tag);
        public decimal Gross => (IsBuy ? 1m : -1m) * (ExitPrice - EntryPrice) * Qty;
    }

    /// <summary>Read-only analysis. Never modifies the database.</summary>
    public static Report Analyze(string dbPath)
    {
        using var conn = Open(dbPath, SqliteOpenMode.ReadOnly);
        return Plan(ReadRows(conn));
    }

    /// <summary>Backup, then dedupe. Returns the report (computed before the change) and the backup path.</summary>
    public static (Report Report, string BackupPath) Apply(string dbPath, DateTime? nowUtc = null)
    {
        var stamp = (nowUtc ?? DateTime.UtcNow).ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var backupPath = $"{dbPath}.bak-{stamp}";
        if (File.Exists(backupPath)) throw new IOException($"Backup target already exists: {backupPath}");

        Report report;
        using (var conn = Open(dbPath, SqliteOpenMode.ReadWrite))
        {
            report = Plan(ReadRows(conn));

            // Backup FIRST; abort (nothing changed) if it fails.
            using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                dest.Open();
                conn.BackupDatabase(dest);
            }

            using var tx = conn.BeginTransaction();
            foreach (var (keeper, newTag) in report.TagUpdates)
            {
                using var up = conn.CreateCommand();
                up.Transaction = tx;
                up.CommandText = "UPDATE Trades SET StrategyTag = $tag WHERE Id = $id";
                up.Parameters.AddWithValue("$tag", newTag);
                up.Parameters.AddWithValue("$id", keeper.Id);
                up.ExecuteNonQuery();
            }
            foreach (var del in report.RowsToDelete)
            {
                using var d = conn.CreateCommand();
                d.Transaction = tx;
                d.CommandText = "DELETE FROM Trades WHERE Id = $id";
                d.Parameters.AddWithValue("$id", del.Id);
                d.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return (report, backupPath);
    }

    /// <summary>CLI entry: <c>dedupe-trades &lt;path-to-quant.db&gt; [--apply]</c>. Returns the exit code.</summary>
    public static int RunCli(string[] args, TextWriter output)
    {
        var rest = args.Skip(1).ToList();
        var apply = rest.Remove("--apply");
        if (rest.Count != 1 || rest[0].StartsWith("--", StringComparison.Ordinal))
        {
            output.WriteLine("Usage: dedupe-trades <path-to-quant.db> [--apply]");
            output.WriteLine("Without --apply this is a DRY RUN: reports what would change and writes nothing.");
            return 2;
        }
        var path = Path.GetFullPath(rest[0]);
        if (!File.Exists(path)) { output.WriteLine($"Database file not found: {path}"); return 2; }

        try
        {
            if (!apply)
            {
                var r = Analyze(path);
                Print(r, output);
                output.WriteLine();
                output.WriteLine("DRY RUN - nothing was changed. Re-run with --apply to back up and dedupe.");
                return 0;
            }
            var (report, backup) = Apply(path);
            Print(report, output);
            output.WriteLine();
            output.WriteLine($"APPLIED. Backup written first: {backup}");
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine($"FAILED (nothing was deleted unless the transaction committed): {ex.Message}");
            return 1;
        }
    }

    public static void Print(Report r, TextWriter w)
    {
        w.WriteLine($"Position records (LIVE_OKX): {r.PositionRecords}");
        w.WriteLine($"Rows to delete: {r.RowsToDelete.Count}; strategy tags to refine on kept rows: {r.TagUpdates.Count}");
        foreach (var d in r.RowsToDelete)
            w.WriteLine($"  delete {d.Id} {d.Symbol} entry={d.EntryTime} exit={d.ExitTime} tag={d.StrategyTag}");
        w.WriteLine($"Before: rows={r.Before.Rows} gross={r.Before.Gross:F2} fees={r.Before.Fees:F2} funding={r.Before.Funding:F2} net={r.Before.Net:F2}");
        w.WriteLine($"After : rows={r.After.Rows} gross={r.After.Gross:F2} fees={r.After.Fees:F2} funding={r.After.Funding:F2} net={r.After.Net:F2}");
    }

    private static SqliteConnection Open(string dbPath, SqliteOpenMode mode)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = dbPath, Mode = mode, Pooling = false }.ToString());
        conn.Open();
        return conn;
    }

    private static List<Row> ReadRows(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT Id, Symbol, EntryTime, ExitTime, StrategyTag, Side, EntryPrice, ExitPrice,
                                   Quantity, TotalFeesPaid, NetFunding
                            FROM Trades
                            WHERE ExecutionMode = $mode AND LifecycleStatus = 'Closed'";
        cmd.Parameters.AddWithValue("$mode", ClosedPositionTradeMapper.LiveExecutionMarker);
        var rows = new List<Row>();
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            var exitRaw = rd.IsDBNull(3) ? null : rd.GetString(3);
            rows.Add(new Row(
                rd.GetString(0), rd.GetString(1), rd.GetString(2), ParseDate(rd.GetString(2)),
                exitRaw, exitRaw is null ? null : ParseDate(exitRaw),
                rd.IsDBNull(4) ? "" : rd.GetString(4),
                string.Equals(rd.GetString(5), "Buy", StringComparison.OrdinalIgnoreCase),
                Dec(rd, 6), Dec(rd, 7), Dec(rd, 8), Dec(rd, 9), Dec(rd, 10)));
        }
        return rows;
    }

    private static decimal Dec(SqliteDataReader rd, int i) =>
        rd.IsDBNull(i) ? 0m : decimal.Parse(Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)!,
            NumberStyles.Any, CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static bool Known(string tag) =>
        !string.IsNullOrWhiteSpace(tag)
        && !string.Equals(tag, ClosedPositionTradeMapper.UnattributedOkxTag, StringComparison.OrdinalIgnoreCase);

    private static Report Plan(List<Row> rows)
    {
        var toDelete = new List<RowInfo>();
        var tagUpdates = new List<(RowInfo, string)>();
        var kept = new List<Row>();
        var groups = rows.GroupBy(r => (r.Symbol, r.Entry.Ticks)).ToList();
        foreach (var g in groups)
        {
            var keeper = g.OrderByDescending(r => r.Exit ?? DateTime.MinValue)
                          .ThenByDescending(r => Known(r.Tag))
                          .ThenBy(r => r.Id, StringComparer.Ordinal)
                          .First();
            kept.Add(keeper);
            toDelete.AddRange(g.Where(r => r.Id != keeper.Id).Select(r => r.Info));
            if (!Known(keeper.Tag))
            {
                var known = g.FirstOrDefault(r => Known(r.Tag));
                if (known is not null) tagUpdates.Add((keeper.Info, known.Tag));
            }
        }
        static Totals Sum(IEnumerable<Row> rs)
        {
            var l = rs.ToList();
            return new Totals(l.Count, l.Sum(r => r.Gross), l.Sum(r => r.Fees), l.Sum(r => r.Funding));
        }
        return new Report(Sum(rows), Sum(kept), groups.Count, toDelete, tagUpdates);
    }
}
