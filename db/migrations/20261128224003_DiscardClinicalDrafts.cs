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
            // The rules that read the column (db/policies/51-draft-discard.sql) go with it, so none is left to fail.
            migrationBuilder.Sql("""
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
