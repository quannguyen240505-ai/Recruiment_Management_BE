using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Data;

internal static class NotificationModel
{
    internal static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NotificationEvent>(e =>
        {
            e.ToTable("NotificationEvents");
            e.HasKey(x => x.EventId);
            e.Property(x => x.EventId).HasMaxLength(64).IsUnicode(false).ValueGeneratedNever();
            e.Property(x => x.RecipientUserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.ApplicationId).HasMaxLength(450).IsRequired();
            e.Property(x => x.InterviewId).HasMaxLength(450);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
            e.Property(x => x.PayloadJson).IsRequired();
            e.Property(x => x.LastErrorCode).HasMaxLength(100);
            e.HasIndex(x => new { x.DeliveredAtUtc, x.NextAttemptAtUtc, x.OccurredAtUtc });
            e.HasOne<User>().WithMany().HasForeignKey(x => x.RecipientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Application>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Interview>().WithMany().HasForeignKey(x => x.InterviewId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<Notification>(e =>
        {
            e.ToTable("Notifications");
            e.HasKey(x => x.NotificationId);
            e.Property(x => x.NotificationId).HasMaxLength(32).IsUnicode(false).ValueGeneratedNever();
            e.Property(x => x.EventId).HasMaxLength(64).IsUnicode(false).IsRequired();
            e.Property(x => x.RecipientUserId).HasMaxLength(450).IsRequired();
            e.Property(x => x.ApplicationId).HasMaxLength(450).IsRequired();
            e.Property(x => x.InterviewId).HasMaxLength(450);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.Message).HasMaxLength(2000).IsRequired();
            e.HasIndex(x => x.EventId).IsUnique();
            e.HasIndex(x => new { x.RecipientUserId, x.CreatedAtUtc, x.NotificationId });
            e.HasOne<NotificationEvent>().WithOne().HasForeignKey<Notification>(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.RecipientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Application>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Interview>().WithMany().HasForeignKey(x => x.InterviewId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
