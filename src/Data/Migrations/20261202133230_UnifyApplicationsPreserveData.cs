using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Recruitment.Api.Data.Migrations
{
    /// <summary>
    /// Unifies known legacy and JobApplications schemas while preserving existing rows.
    /// Designed for a database with 20261201055149_AddJobApplicationSchema applied.
    /// Legacy references are retained but never automatically linked to a CV.
    /// </summary>
    public partial class UnifyApplicationsPreserveData : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // EF SQL Server executes this migration in a transaction on one connection.
            // Archive the known legacy rows in a session-local buffer; rollback restores
            // both original tables if any later operation fails. Never infer CV identity.
            migrationBuilder.Sql(@"
                IF OBJECT_ID(N'dbo.JobApplications', N'U') IS NULL
                    THROW 51001, 'Expected dbo.JobApplications does not exist.', 1;
                IF @@TRANCOUNT = 0
                    THROW 51002, 'Application unification requires a transaction.', 1;
                CREATE TABLE #RecruitmentLegacyApplications (
                    ApplicationId nvarchar(450) COLLATE DATABASE_DEFAULT NOT NULL,
                    CandidateId nvarchar(450) COLLATE DATABASE_DEFAULT NOT NULL,
                    JobId nvarchar(450) COLLATE DATABASE_DEFAULT NOT NULL,
                    LegacyCvId nvarchar(max) COLLATE DATABASE_DEFAULT NOT NULL,
                    CoverLetter nvarchar(max) COLLATE DATABASE_DEFAULT NULL,
                    Status nvarchar(30) COLLATE DATABASE_DEFAULT NOT NULL,
                    AppliedAtUtc datetime2 NOT NULL
                );
                IF OBJECT_ID(N'dbo.Applications', N'U') IS NOT NULL
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory
                        WHERE MigrationId = N'20261129041147_AddApplicationsSchema')
                        THROW 51002, 'Unexpected Applications schema/history; manual reconciliation required.', 1;
                    IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.Applications')) <> 7
                        OR ISNULL(COL_LENGTH(N'dbo.Applications',N'CvId'),0) <> -1
                        OR COL_LENGTH(N'dbo.Applications', N'LegacyCvId') IS NOT NULL
                        OR EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID(N'dbo.Applications'))
                        THROW 51002, 'Unexpected legacy Applications schema.', 1;
                    EXEC(N'INSERT INTO #RecruitmentLegacyApplications
                        (ApplicationId,CandidateId,JobId,LegacyCvId,CoverLetter,Status,AppliedAtUtc)
                        SELECT ApplicationId,CandidateId,JobId,CvId,CoverLetter,Status,AppliedAtUtc
                        FROM dbo.Applications WITH (TABLOCKX,HOLDLOCK);');
                    IF EXISTS (SELECT 1 FROM #RecruitmentLegacyApplications l
                        JOIN dbo.JobApplications j WITH (TABLOCKX,HOLDLOCK)
                          ON l.ApplicationId=j.ApplicationId OR
                             (l.CandidateId=j.CandidateId AND l.JobId=j.JobId))
                        THROW 51002, 'Conflicting legacy applications; no automatic deduplication.', 1;
                    IF EXISTS (SELECT 1 FROM #RecruitmentLegacyApplications
                        WHERE Status COLLATE Latin1_General_100_BIN2 NOT IN
                        (N'APPLIED',N'UNDER_REVIEW',N'SHORTLISTED',N'INTERVIEW',N'ACCEPTED',N'REJECTED',N'CANCELLED'))
                        THROW 51002, 'Unknown legacy application status.', 1;
                    -- All rows are buffered inside the same transaction. No history edits.
                    EXEC(N'DROP TABLE dbo.Applications;');
                END;
                ELSE IF EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory
                    WHERE MigrationId = N'20261129041147_AddApplicationsSchema')
                    THROW 51002, 'Legacy migration history exists but Applications is missing.', 1;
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

            migrationBuilder.Sql("ALTER TABLE dbo.Applications ALTER COLUMN CvId nvarchar(32) NULL;");
            migrationBuilder.AddColumn<string>(
                name: "LegacyCvId", table: "Applications", type: "nvarchar(max)", nullable: true);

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
            migrationBuilder.Sql(@"
                INSERT INTO dbo.Applications
                    (ApplicationId,CandidateId,JobId,CvId,LegacyCvId,CoverLetter,Status,AppliedAtUtc)
                SELECT ApplicationId,CandidateId,JobId,NULL,LegacyCvId,CoverLetter,Status,AppliedAtUtc
                FROM #RecruitmentLegacyApplications;
                IF @@ROWCOUNT <> (SELECT COUNT(*) FROM #RecruitmentLegacyApplications)
                    THROW 51002, 'Legacy application row count mismatch.', 1;
                DROP TABLE #RecruitmentLegacyApplications;
            ");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Use a verified database backup to roll back application unification.");
        }
    }
}
