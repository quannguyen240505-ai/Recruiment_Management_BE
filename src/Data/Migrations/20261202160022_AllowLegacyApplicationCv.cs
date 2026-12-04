using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
namespace Recruitment.Api.Data.Migrations;

public partial class AllowLegacyApplicationCv : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(@"
            IF OBJECT_ID(N'dbo.Applications',N'U') IS NULL
                THROW 51002, 'Applications missing.', 1;
            IF COL_LENGTH(N'dbo.Applications',N'LegacyCvId') IS NULL
            BEGIN
                ALTER TABLE dbo.Applications DROP CONSTRAINT FK_Applications_CandidateCvs_CvId;
                DROP INDEX IX_Applications_CvId ON dbo.Applications;
                ALTER TABLE dbo.Applications ALTER COLUMN CvId nvarchar(32) NULL;
                ALTER TABLE dbo.Applications ADD LegacyCvId nvarchar(max) NULL;
                CREATE INDEX IX_Applications_CvId ON dbo.Applications(CvId);
                ALTER TABLE dbo.Applications WITH CHECK ADD CONSTRAINT FK_Applications_CandidateCvs_CvId
                    FOREIGN KEY (CvId) REFERENCES dbo.CandidateCvs(CvId) ON DELETE NO ACTION;
            END;
            IF COLUMNPROPERTY(OBJECT_ID(N'dbo.Applications'),N'CvId','AllowsNull') <> 1
                THROW 51002, 'Unexpected CvId schema.', 1;
        ");
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException("Use a verified backup to roll back legacy CV compatibility.");
    }
}
