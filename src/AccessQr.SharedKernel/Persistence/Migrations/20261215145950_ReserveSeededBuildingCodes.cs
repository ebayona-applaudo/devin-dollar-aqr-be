using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.SharedKernel.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReserveSeededBuildingCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (
                    SELECT 1 FROM sys.sequences
                    WHERE schema_id = SCHEMA_ID(N'identifiers') AND name = N'Building'
                        AND CONVERT(bigint, current_value) < 3
                )
                    ALTER SEQUENCE [identifiers].[Building] RESTART WITH 3;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Never rewind an allocated business code.
        }
    }
}
