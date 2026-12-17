using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Data;

internal static class CandidateProfileModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CandidateProfile>(e =>
        {
            e.ToTable("CandidateProfiles");
            e.HasKey(x => x.CandidateProfileId);
            e.HasIndex(x => x.UserId).IsUnique();
            e.HasOne(x => x.User).WithOne()
                .HasForeignKey<CandidateProfile>(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.DateOfBirth).HasColumnType("date");
            e.Property(x => x.Location).HasMaxLength(255);
            e.Property(x => x.Headline).HasMaxLength(255);
            e.Property(x => x.AvatarUrl).HasMaxLength(500);
            e.HasMany(x => x.Educations).WithOne().HasForeignKey(x => x.CandidateProfileId);
            e.HasMany(x => x.Experiences).WithOne().HasForeignKey(x => x.CandidateProfileId);
            e.HasMany(x => x.Skills).WithOne().HasForeignKey(x => x.CandidateProfileId);
        });
        modelBuilder.Entity<Education>(e =>
        {
            e.ToTable("Educations");
            e.HasKey(x => x.EducationId);
            e.Property(x => x.SchoolName).HasMaxLength(255).IsRequired();
            e.Property(x => x.Degree).HasMaxLength(100);
            e.Property(x => x.Major).HasMaxLength(150);
            e.Property(x => x.StartDate).HasColumnType("date");
            e.Property(x => x.EndDate).HasColumnType("date");
        });
        modelBuilder.Entity<Experience>(e =>
        {
            e.ToTable("Experiences");
            e.HasKey(x => x.ExperienceId);
            e.Property(x => x.CompanyName).HasMaxLength(255).IsRequired();
            e.Property(x => x.JobTitle).HasMaxLength(150).IsRequired();
            e.Property(x => x.StartDate).HasColumnType("date");
            e.Property(x => x.EndDate).HasColumnType("date");
        });
        modelBuilder.Entity<CandidateSkill>(e =>
        {
            e.ToTable("CandidateSkills");
            e.HasKey(x => new { x.CandidateProfileId, x.SkillId });
            e.Property(x => x.Proficiency).HasMaxLength(50);
            e.HasOne(x => x.Skill).WithMany().HasForeignKey(x => x.SkillId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
