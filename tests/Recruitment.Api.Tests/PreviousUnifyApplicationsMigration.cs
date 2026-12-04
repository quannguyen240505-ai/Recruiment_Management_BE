using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Recruitment.Api.Tests.LegacyFixtures
{
    /// <summary>
    /// Renames JobApplications to Applications while preserving existing rows.
    /// Designed for a database with 20261201055149_AddJobApplicationSchema applied.
    /// Do not apply blindly to a database that already has an Applications table.
    /// </summary>
    internal sealed class PreviousUnifyApplicationsMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Stop before any schema change if the starting state is unexpected.
            migrationBuilder.Sql(@"
                IF OBJECT_ID(N'dbo.JobApplications', N'U') IS NULL
                BEGIN
                    THROW 51001, 'Expected dbo.JobApplications does not exist.', 1;
                END;
                IF OBJECT_ID(N'dbo.Applications', N'U') IS NOT NULL
                BEGIN
                    THROW 51002, 'dbo.Applications already exists. Resolve data/schema before migration.', 1;
                END;
            ");

            // Remove constraints/indexes by their old names, without dropping the table.
            migrationBuilder.DropForeignKey(
                name: "FK_JobApplications_CandidateCvs_CvId",
                table: "JobApplications");
            migrationBuilder.DropForeignKey(
                name: "FK_JobApplications_Jobs_JobId",
                table: "JobApplications");
            migrationBuilder.DropForeignKey(
                name: "FK_JobApplications_Users_CandidateId",
                table: "JobApplications");

            migrationBuilder.DropIndex(
                name: "IX_JobApplications_CandidateId_JobId",
                table: "JobApplications");
            migrationBuilder.DropIndex(
                name: "IX_JobApplications_CvId",
                table: "JobApplications");
            migrationBuilder.DropIndex(
                name: "IX_JobApplications_JobId",
                table: "JobApplications");

            migrationBuilder.DropPrimaryKey(
                name: "PK_JobApplications",
                table: "JobApplications");

            migrationBuilder.RenameTable(
                name: "JobApplications",
                newName: "Applications");

            migrationBuilder.AlterColumn<string>(
                name: "ApplicationId",
                table: "Applications",
                type: "nvarchar(450)",
                maxLength: 450,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(32)",
                oldMaxLength: 32);

            migrationBuilder.AlterColumn<string>(
                name: "Status",
                table: "Applications",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(20)",
                oldMaxLength: 20);

            migrationBuilder.AddColumn<string>(
                name: "CoverLetter",
                table: "Applications",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddPrimaryKey(
                name: "PK_Applications",
                table: "Applications",
                column: "ApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_Applications_CandidateId_JobId",
                table: "Applications",
                columns: new[] { "CandidateId", "JobId" },
                unique: true);
            migrationBuilder.CreateIndex(
                name: "IX_Applications_CvId",
                table: "Applications",
                column: "CvId");
            migrationBuilder.CreateIndex(
                name: "IX_Applications_JobId",
                table: "Applications",
                column: "JobId");

            migrationBuilder.AddForeignKey(
                name: "FK_Applications_CandidateCvs_CvId",
                table: "Applications",
                column: "CvId",
                principalTable: "CandidateCvs",
                principalColumn: "CvId",
                onDelete: ReferentialAction.Restrict);
            migrationBuilder.AddForeignKey(
                name: "FK_Applications_Jobs_JobId",
                table: "Applications",
                column: "JobId",
                principalTable: "Jobs",
                principalColumn: "JobId",
                onDelete: ReferentialAction.Restrict);
            migrationBuilder.AddForeignKey(
                name: "FK_Applications_Users_CandidateId",
                table: "Applications",
                column: "CandidateId",
                principalTable: "Users",
                principalColumn: "UserId",
                onDelete: ReferentialAction.Restrict);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Prevent silent truncation or loss if rollback is attempted later.
            migrationBuilder.Sql(@"
                IF OBJECT_ID(N'dbo.Applications', N'U') IS NULL
                BEGIN
                    THROW 51003, 'Expected dbo.Applications does not exist.', 1;
                END;
                IF EXISTS (
                    SELECT 1 FROM dbo.Applications
                    WHERE LEN(ApplicationId) > 32 OR LEN(Status) > 20
                       OR CoverLetter IS NOT NULL
                )
                BEGIN
                    THROW 51004, 'Rollback would truncate data or delete CoverLetter. Refusing rollback.', 1;
                END;
            ");

            migrationBuilder.DropForeignKey(
                name: "FK_Applications_CandidateCvs_CvId",
                table: "Applications");
            migrationBuilder.DropForeignKey(
                name: "FK_Applications_Jobs_JobId",
                table: "Applications");
            migrationBuilder.DropForeignKey(
                name: "FK_Applications_Users_CandidateId",
                table: "Applications");

            migrationBuilder.DropIndex(
                name: "IX_Applications_CandidateId_JobId",
                table: "Applications");
            migrationBuilder.DropIndex(
                name: "IX_Applications_CvId",
                table: "Applications");
            migrationBuilder.DropIndex(
                name: "IX_Applications_JobId",
                table: "Applications");

            migrationBuilder.DropPrimaryKey(
                name: "PK_Applications",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "CoverLetter",
                table: "Applications");

            migrationBuilder.AlterColumn<string>(
                name: "ApplicationId",
                table: "Applications",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(450)",
                oldMaxLength: 450);

            migrationBuilder.AlterColumn<string>(
                name: "Status",
                table: "Applications",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(30)",
                oldMaxLength: 30);

            migrationBuilder.RenameTable(
                name: "Applications",
                newName: "JobApplications");

            migrationBuilder.AddPrimaryKey(
                name: "PK_JobApplications",
                table: "JobApplications",
                column: "ApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_JobApplications_CandidateId_JobId",
                table: "JobApplications",
                columns: new[] { "CandidateId", "JobId" },
                unique: true);
            migrationBuilder.CreateIndex(
                name: "IX_JobApplications_CvId",
                table: "JobApplications",
                column: "CvId");
            migrationBuilder.CreateIndex(
                name: "IX_JobApplications_JobId",
                table: "JobApplications",
                column: "JobId");

            migrationBuilder.AddForeignKey(
                name: "FK_JobApplications_CandidateCvs_CvId",
                table: "JobApplications",
                column: "CvId",
                principalTable: "CandidateCvs",
                principalColumn: "CvId",
                onDelete: ReferentialAction.Restrict);
            migrationBuilder.AddForeignKey(
                name: "FK_JobApplications_Jobs_JobId",
                table: "JobApplications",
                column: "JobId",
                principalTable: "Jobs",
                principalColumn: "JobId",
                onDelete: ReferentialAction.Restrict);
            migrationBuilder.AddForeignKey(
                name: "FK_JobApplications_Users_CandidateId",
                table: "JobApplications",
                column: "CandidateId",
                principalTable: "Users",
                principalColumn: "UserId",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
