using System.Globalization;
using Ehr.Data.Patients;
using Microsoft.EntityFrameworkCore;

namespace Ehr.Data;

// Reads for sync pulls, by transaction ID, never by timestamp: transactions commit out of order, so a timestamp
// bookmark can skip a change for good. Run both reads in one REPEATABLE READ transaction, so they share a snapshot.
public static class ChangeLog
{
    // The next pull's bookmark: every transaction with a lower ID has finished, so its changes are visible to this
    // snapshot. Anything still running, or started later, has an ID at or above it.
    public static async Task<ulong> WatermarkAsync(EhrDbContext db, CancellationToken cancellationToken) =>
        ulong.Parse(
            await db.Database.SqlQuery<string>($"SELECT pg_snapshot_xmin(pg_current_snapshot())::text AS \"Value\"")
                .SingleAsync(cancellationToken),
            CultureInfo.InvariantCulture);

    // The watermark, and in the same statement how far this copy's WAL has got (WalPosition.OfThisCopyAsync): on the
    // clinic's server, read in the snapshot's transaction once the snapshot is taken (setting the user context is its
    // first statement), so the position is at or past every commit the snapshot holds, one round trip fewer than reading
    // it after the reads.
    public static async Task<(ulong Watermark, string? Position)> WatermarkAndPositionAsync(EhrDbContext db, CancellationToken cancellationToken)
    {
        // The columns are named as the model names a property (snake case).
        var row = await db.Database.SqlQueryRaw<WatermarkRow>(
                $"SELECT pg_snapshot_xmin(pg_current_snapshot())::text AS watermark, {WalPosition.OfThisCopy} AS wal_position")
            .SingleAsync(cancellationToken);
        return (ulong.Parse(row.Watermark, CultureInfo.InvariantCulture), row.WalPosition);
    }

    sealed record WatermarkRow(string Watermark, string? WalPosition);

    // The quick texts that transactions with IDs from `from` up to (not including) `to` inserted or updated, as
    // they are now.
    public static IQueryable<QuickText> QuickTextsChanged(EhrDbContext db, ulong from, ulong to) =>
        db.QuickTexts.FromSql(
            $"""
            SELECT * FROM ehr.quick_texts WHERE id IN (
                SELECT row_id FROM ehr.change_log
                WHERE table_name = 'quick_texts'
                  AND transaction_id >= {from.ToString(CultureInfo.InvariantCulture)}::xid8
                  AND transaction_id < {to.ToString(CultureInfo.InvariantCulture)}::xid8)
            """);
    public static IQueryable<ClinicalDraft> ClinicalDraftsChanged(EhrDbContext db, ulong from, ulong to) =>
        db.ClinicalDrafts.FromSql(
            $"""
            SELECT * FROM ehr.clinical_drafts WHERE id IN (
                SELECT row_id FROM ehr.change_log
                WHERE table_name = 'clinical_drafts'
                  AND transaction_id >= {from.ToString(CultureInfo.InvariantCulture)}::xid8
                  AND transaction_id < {to.ToString(CultureInfo.InvariantCulture)}::xid8)
            """);
}
