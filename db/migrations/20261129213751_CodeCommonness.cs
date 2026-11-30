using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Ehr.Migrations
{
    /// <inheritdoc />
    public partial class CodeCommonness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "commonness",
                schema: "ehr",
                table: "clinical_codes",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<string>(
                name: "search_keys",
                schema: "ehr",
                table: "clinical_codes",
                type: "character varying(300)",
                maxLength: 300,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_words",
                schema: "ehr",
                table: "clinical_codes",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "CASE WHEN commonness > 0 THEN to_tsvector('simple'::regconfig, display::text || ' ' || search_keys::text) END",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "ix_clinical_codes_kind_commonness",
                schema: "ehr",
                table: "clinical_codes",
                columns: new[] { "kind", "commonness" },
                filter: "commonness > 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_clinical_codes_kind_commonness",
                schema: "ehr",
                table: "clinical_codes");

            migrationBuilder.DropColumn(
                name: "search_words",
                schema: "ehr",
                table: "clinical_codes");

            migrationBuilder.DropColumn(
                name: "commonness",
                schema: "ehr",
                table: "clinical_codes");

            migrationBuilder.DropColumn(
                name: "search_keys",
                schema: "ehr",
                table: "clinical_codes");
        }
    }
}
