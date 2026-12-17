using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<PasswordResetRequest> PasswordResetRequests => Set<PasswordResetRequest>();

    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Company> Companies => Set<Company>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobSkill> JobSkills => Set<JobSkill>();

    public DbSet<CandidateProfile> CandidateProfiles => Set<CandidateProfile>();
    public DbSet<Education> Educations => Set<Education>();
    public DbSet<Experience> Experiences => Set<Experience>();
    public DbSet<CandidateSkill> CandidateSkills => Set<CandidateSkill>();
    public DbSet<CandidateCv> CandidateCvs => Set<CandidateCv>();
    public DbSet<FavoriteJob> FavoriteJobs => Set<FavoriteJob>();
    public DbSet<Application> Applications => Set<Application>();
    public DbSet<ApplicationStatusHistory> ApplicationStatusHistories => Set<ApplicationStatusHistory>();
    public DbSet<NotificationEvent> NotificationEvents => Set<NotificationEvent>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<Interview> Interviews => Set<Interview>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        CandidateProfileModel.Configure(modelBuilder);
        NotificationModel.Configure(modelBuilder);
        modelBuilder.ApplyConfiguration(new InterviewConfiguration());

        // SCRUM-169: Keep historical CV versions for Application records.
        modelBuilder.Entity<CandidateCv>(e =>
        {
            e.ToTable("CandidateCvs");
            e.HasKey(x => x.CvId);
            e.Property(x => x.CvId).HasMaxLength(32);
            e.Property(x => x.UserId).IsRequired().HasMaxLength(450);
            e.Property(x => x.OriginalFileName).IsRequired().HasMaxLength(255);
            e.Property(x => x.StorageKey).IsRequired().HasMaxLength(128);
            e.Property(x => x.ContentType).IsRequired().HasMaxLength(100);
            e.Property(x => x.ReplacedByCvId).HasMaxLength(32);
            // A CV version may be retired only once, even across requests/instances.
            e.Property(x => x.DeletedAtUtc).IsConcurrencyToken();
            e.HasIndex(x => new { x.UserId, x.DeletedAtUtc });
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // SCRUM-173: a candidate can save a job at most once.
        modelBuilder.Entity<FavoriteJob>(e =>
        {
            e.ToTable("FavoriteJobs");
            e.HasKey(x => new { x.CandidateId, x.JobId });
            e.Property(x => x.CandidateId).IsRequired().HasMaxLength(450);
            e.Property(x => x.JobId).IsRequired().HasMaxLength(450);
            e.Property(x => x.SavedAtUtc).IsRequired();
            e.HasOne(x => x.Candidate).WithMany().HasForeignKey(x => x.CandidateId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Job).WithMany().HasForeignKey(x => x.JobId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // SCRUM-177: one application per Candidate + Job, preserving the original CV version.
        modelBuilder.Entity<Application>(e =>
        {
            e.ToTable("Applications");
            e.HasKey(x => x.ApplicationId);
            e.Property(x => x.ApplicationId).IsRequired().HasMaxLength(450);
            e.Property(x => x.CandidateId).IsRequired().HasMaxLength(450);
            e.Property(x => x.JobId).IsRequired().HasMaxLength(450);
            e.Property(x => x.CvId).IsRequired(false).HasMaxLength(32);
            e.Property(x => x.LegacyCvId);
            e.Property(x => x.Status).HasConversion<string>().IsRequired().HasMaxLength(30).IsConcurrencyToken();
            e.Property(x => x.StatusVersion).IsRequired().HasDefaultValue(0L).IsConcurrencyToken();
            e.Property(x => x.AppliedAtUtc).IsRequired();
            e.HasIndex(x => new { x.CandidateId, x.JobId }).IsUnique();
            e.HasOne(x => x.Candidate).WithMany().HasForeignKey(x => x.CandidateId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Job).WithMany().HasForeignKey(x => x.JobId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Cv).WithMany().HasForeignKey(x => x.CvId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // SCRUM-32: Preserve application status transition history.
        modelBuilder.Entity<ApplicationStatusHistory>(e =>
        {
            e.ToTable("ApplicationStatusHistories");
            e.HasKey(x => x.HistoryId);
            e.Property(x => x.HistoryId).HasMaxLength(32);
            e.Property(x => x.ApplicationId).IsRequired().HasMaxLength(450);
            e.Property(x => x.ChangedByUserId).IsRequired().HasMaxLength(450);
            e.Property(x => x.FromStatus).HasConversion<string>().IsRequired().HasMaxLength(30);
            e.Property(x => x.ToStatus).HasConversion<string>().IsRequired().HasMaxLength(30);
            e.Property(x => x.ChangedAtUtc).IsRequired();
            e.HasIndex(x => new { x.ApplicationId, x.ChangedAtUtc });
            e.HasOne(x => x.Application).WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.ChangedByUser).WithMany().HasForeignKey(x => x.ChangedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Role>(e =>
        {
            e.ToTable("Role");
            e.HasKey(x => x.RoleId);
            e.Property(x => x.RoleName).IsRequired().HasMaxLength(50);

            // Seed data theo y├¬u cß║ºu
            e.HasData(
                new Role { RoleId = "CANDIDATE", RoleName = "Candidate", Description = "ß╗¿ng vi├¬n" },
                new Role { RoleId = "RECRUITER", RoleName = "Recruiter", Description = "Nh├á tuyß╗ân dß╗Ñng" },
                new Role { RoleId = "ADMIN", RoleName = "Admin", Description = "Quß║ún trß╗ï vi├¬n" });

            modelBuilder.Entity<JobSkill>(e =>
            {
                e.HasKey(js => new { js.JobId, js.SkillId });
                e.HasOne(js => js.Job).WithMany(j => j.JobSkills).HasForeignKey(js => js.JobId);
                e.HasOne(js => js.Skill).WithMany(s => s.JobSkills).HasForeignKey(js => js.SkillId);
            });
            modelBuilder.Entity<Job>(e =>
            {
                e.Property(x => x.JobType).HasConversion<string>();
                e.Property(x => x.Status).HasConversion<string>();
                e.Property(x => x.SalaryMin).HasColumnType("decimal(18,2)");
                e.Property(x => x.SalaryMax).HasColumnType("decimal(18,2)");
            });
        });

        modelBuilder.Entity<PasswordResetRequest>(e =>
        {
            e.ToTable("PasswordResetRequests");
            e.HasKey(r => r.ResetRequestId);
            e.Property(r => r.ResetRequestId).HasMaxLength(36);
            e.Property(r => r.TokenHash).HasMaxLength(64).IsRequired();
            e.HasIndex(r => r.TokenHash).IsUnique();
            e.Property(r => r.PasswordHashAtIssue).HasMaxLength(512).IsRequired();
            e.Property(r => r.EmailAtIssue).HasMaxLength(256).IsRequired();
            e.HasIndex(r => new { r.DeliveredAtUtc, r.NextDeliveryAtUtc });
            e.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("Users");
            e.HasKey(x => x.UserId);
            e.Property(x => x.AuthVersion).HasDefaultValue(0L).IsConcurrencyToken();

            // Cß║Ñu h├¼nh Unique (Kh├┤ng ph├ón biß╗çt hoa th╞░ß╗¥ng l├á mß║╖c ─æß╗ïnh cß╗ºa SQL Server)
            e.HasIndex(x => x.Username).IsUnique();
            e.HasIndex(x => x.Email).IsUnique();
            e.HasIndex(x => x.GoogleId).IsUnique(); // Chß╗ë unique khi c├│ gi├í trß╗ï (SQL Server tß╗▒ xß╗¡ l├╜ ─æ╞░ß╗úc nhiß╗üu NULL)

            // Cß║Ñu h├¼nh ─æß╗Ö d├ái v├á bß║»t buß╗Öc
            e.Property(x => x.Username).IsRequired().HasMaxLength(100);
            e.Property(x => x.Email).IsRequired().HasMaxLength(256);
            e.Property(x => x.FullName).IsRequired().HasMaxLength(200);
            e.Property(x => x.PasswordHash).HasMaxLength(512);
            e.Property(x => x.GoogleId).HasMaxLength(100);

            // L╞░u Enum AccountStatus d╞░ß╗¢i dß║íng String trong DB cho dß╗à ─æß╗ìc
            e.Property(x => x.AccountStatus)
             .HasConversion<string>()
             .HasMaxLength(20)
             .IsRequired();

            // Cß║Ñu h├¼nh quan hß╗ç
            e.HasOne(x => x.Role)
             .WithMany(r => r.Users)
             .HasForeignKey(x => x.RoleId)
             .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
