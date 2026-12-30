using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FaceAttendance.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OneActiveEnrollmentPerStudent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Enrollments_OneActivePerStudent",
                table: "Enrollments",
                columns: new[] { "StudentId", "Status" },
                unique: true,
                filter: "\"Status\" IN ('submitted', 'approved')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Enrollments_OneActivePerStudent",
                table: "Enrollments");
        }
    }
}
