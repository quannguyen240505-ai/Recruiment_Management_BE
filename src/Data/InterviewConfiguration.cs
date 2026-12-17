using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Data;

internal sealed class InterviewConfiguration : IEntityTypeConfiguration<Interview>
{
    public void Configure(EntityTypeBuilder<Interview> interview)
    {
        interview.ToTable("Interviews");
        interview.HasKey(value => value.InterviewId);
        interview.Property(value => value.InterviewId).HasMaxLength(450);
        interview.Property(value => value.ApplicationId).HasMaxLength(450).IsRequired();
        interview.HasIndex(value => value.ApplicationId).IsUnique();
        interview.HasOne(value => value.Application).WithOne()
            .HasForeignKey<Interview>(value => value.ApplicationId).OnDelete(DeleteBehavior.Restrict);
        interview.Property(value => value.Mode).HasConversion<string>().HasMaxLength(10);
        interview.Property(value => value.ConfirmationStatus).HasConversion<string>().HasMaxLength(10);
        interview.Property(value => value.MeetingLink).HasMaxLength(2048);
        interview.Property(value => value.Location).HasMaxLength(500);
        interview.Property(value => value.ResultNote).HasMaxLength(2000);
        interview.Property(value => value.Version).IsConcurrencyToken();
    }
}
