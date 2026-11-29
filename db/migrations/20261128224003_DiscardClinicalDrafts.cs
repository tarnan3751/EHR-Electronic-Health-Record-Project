using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ehr.Migrations
{
    /// <inheritdoc />
    public partial class DiscardClinicalDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "discarded_at",
                schema: "ehr",
                table: "clinical_drafts",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Written by hand. Undone only while no draft has been discarded: without the column, each discarded draft
            // would come back as an empty draft its author could write in again. Drafts are private to their authors, so
            // the owner sees none under forced row-level security: it is lifted on clinical_drafts for the check alone, as
            // the table's owner, and put back before anything is refused, in this transaction either way. Then the rules
            // that read the column (db/policies/51-draft-discard.sql) go with it, so none is left to fail.
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    forced boolean := (SELECT relforcerowsecurity FROM pg_class WHERE oid = 'ehr.clinical_drafts'::regclass);
                    discarded boolean;
                BEGIN
                    IF forced THEN
                        ALTER TABLE ehr.clinical_drafts NO FORCE ROW LEVEL SECURITY;
                    END IF;
                    discarded := EXISTS (SELECT 1 FROM ehr.clinical_drafts WHERE discarded_at IS NOT NULL);
                    IF forced THEN
                        ALTER TABLE ehr.clinical_drafts FORCE ROW LEVEL SECURITY;
                    END IF;
                    IF discarded THEN
                        RAISE EXCEPTION 'Migration DiscardClinicalDrafts is not undone: drafts have been discarded, and each would come back as a draft to write in'
                            USING ERRCODE = '55000';
                    END IF;
                END
                $$;
                DROP TRIGGER IF EXISTS clinical_drafts_discard ON ehr.clinical_drafts;
                DROP TRIGGER IF EXISTS ai_note_reviews_discarded_draft ON ehr.ai_note_reviews;
                DROP FUNCTION IF EXISTS ehr.guard_draft_discard();
                DROP FUNCTION IF EXISTS ehr.refuse_review_of_discarded_draft();
                """);

            migrationBuilder.DropColumn(
                name: "discarded_at",
                schema: "ehr",
                table: "clinical_drafts");
        }
    }
}
