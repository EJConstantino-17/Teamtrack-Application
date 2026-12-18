using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
    : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<ProjectGroup> ProjectGroups => Set<ProjectGroup>();
    public DbSet<GroupMember> GroupMembers => Set<GroupMember>();
    public DbSet<GroupInvitation> GroupInvitations => Set<GroupInvitation>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<ProjectInvitation> ProjectInvitations => Set<ProjectInvitation>();
    public DbSet<ProjectTask> ProjectTasks => Set<ProjectTask>();
    public DbSet<TaskAssignment> TaskAssignments => Set<TaskAssignment>();
    public DbSet<Deliverable> Deliverables => Set<Deliverable>();
    public DbSet<PeerEvaluation> PeerEvaluations => Set<PeerEvaluation>();
    public DbSet<PeerEvaluationSubmission> PeerEvaluationSubmissions => Set<PeerEvaluationSubmission>();
    public DbSet<PeerRating> PeerRatings => Set<PeerRating>();
    public DbSet<ProjectActivity> ProjectActivities => Set<ProjectActivity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<ProjectGroup>(group =>
        {
            group.HasIndex(item => item.CreatedById);
            group.Property(item => item.NormalizedName).HasMaxLength(150)
                .UseCollation("Latin1_General_100_CI_AS_KS_WS");
            group.HasIndex(item => new { item.CreatedById, item.NormalizedName })
                .IsUnique().HasFilter("[HasLegacyNameConflict] = 0")
                .HasDatabaseName("UX_ProjectGroups_Creator_NormalizedName");
        });

        modelBuilder.Entity<GroupMember>(member =>
        {
            member.HasIndex(item => item.UserId);
            member.HasIndex(item => new { item.GroupId, item.UserId }).IsUnique();
            member.HasOne(item => item.Group).WithMany().HasForeignKey(item => item.GroupId);
            member.HasOne(item => item.User).WithMany().HasForeignKey(item => item.UserId);
        });

        modelBuilder.Entity<GroupInvitation>()
            .HasIndex(item => new { item.InvitedById, item.RecipientId }).IsUnique();

        modelBuilder.Entity<ApplicationUser>()
            .HasIndex(user => user.NormalizedEmail)
            .IsUnique()
            .HasDatabaseName("EmailIndex");

        modelBuilder.Entity<Project>()
            .ToTable(table => table.HasCheckConstraint("CK_Projects_Dates", "[TargetEndDate] >= [StartDate]"));

        modelBuilder.Entity<ProjectMember>(member =>
        {
            member.HasAlternateKey(item => new { item.ProjectId, item.Id });
            member.HasIndex(item => new { item.ProjectId, item.UserId }).IsUnique();
        });

        modelBuilder.Entity<ProjectInvitation>(invitation =>
        {
            invitation.HasIndex(item => item.TokenHash).IsUnique();
            invitation.HasOne(item => item.InvitedBy).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.InvitedByMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
            invitation.HasOne(item => item.AcceptedBy).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.AcceptedByMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
        });

        modelBuilder.Entity<ProjectTask>(task =>
        {
            task.HasAlternateKey(item => new { item.ProjectId, item.Id });
            task.HasIndex(item => new { item.ProjectId, item.Deadline });
            task.HasOne(item => item.ApprovedBy).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.ApprovedByMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
            task.ToTable(table => table.HasCheckConstraint("CK_ProjectTasks_Approval",
                "([Status] IN (0, 1, 2) AND [ApprovedAt] IS NULL AND [ApprovedByMemberId] IS NULL) "
                + "OR ([Status] = 3 AND [ApprovedAt] IS NOT NULL AND [ApprovedByMemberId] IS NOT NULL)"));
        });

        modelBuilder.Entity<TaskAssignment>(assignment =>
        {
            assignment.HasKey(item => new { item.ProjectId, item.ProjectTaskId, item.ProjectMemberId });
            assignment.HasOne(item => item.Task).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.ProjectTaskId })
                .HasPrincipalKey(task => new { task.ProjectId, task.Id });
            assignment.HasOne(item => item.Member).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.ProjectMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
        });

        modelBuilder.Entity<Deliverable>(deliverable =>
        {
            deliverable.HasOne(item => item.Task).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.ProjectTaskId })
                .HasPrincipalKey(task => new { task.ProjectId, task.Id });
            deliverable.HasOne(item => item.SubmittedBy).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.SubmittedByMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
            deliverable.ToTable(table => table.HasCheckConstraint("CK_Deliverables_Content",
                "[LinkUrl] IS NOT NULL OR [StorageKey] IS NOT NULL"));
        });

        modelBuilder.Entity<PeerEvaluation>(evaluation =>
        {
            evaluation.HasKey(item => item.ProjectId);
            evaluation.HasOne(item => item.Project).WithMany()
                .HasForeignKey(item => item.ProjectId);
            evaluation.HasOne(item => item.OpenedBy).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.OpenedByMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
        });

        modelBuilder.Entity<PeerEvaluationSubmission>(submission =>
        {
            submission.HasKey(item => new { item.ProjectId, item.RaterMemberId });
            submission.HasOne(item => item.Rater).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.RaterMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
        });

        modelBuilder.Entity<PeerRating>(rating =>
        {
            rating.HasKey(item => new { item.ProjectId, item.RaterMemberId, item.RatedMemberId });
            rating.HasOne(item => item.Submission).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.RaterMemberId });
            rating.HasOne(item => item.RatedMember).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.RatedMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
            rating.ToTable(table =>
            {
                table.HasCheckConstraint("CK_PeerRatings_NoSelfRating", "[RaterMemberId] <> [RatedMemberId]");
                table.HasCheckConstraint("CK_PeerRatings_Range",
                    "[QualityOfWork] BETWEEN 1 AND 5 AND [Reliability] BETWEEN 1 AND 5 "
                    + "AND [Teamwork] BETWEEN 1 AND 5 AND [Participation] BETWEEN 1 AND 5");
            });
        });

        modelBuilder.Entity<ProjectActivity>(activity =>
        {
            activity.HasIndex(item => new { item.ProjectId, item.OccurredAt });
            activity.HasOne(item => item.Actor).WithMany()
                .HasForeignKey(item => new { item.ProjectId, item.ActorMemberId })
                .HasPrincipalKey(member => new { member.ProjectId, member.Id });
            activity.ToTable(table => table.HasTrigger("TR_ProjectActivities_AppendOnly"));
        });

        // Preserve project records and let workflows control removal explicitly.
        foreach (var entity in modelBuilder.Model.GetEntityTypes()
            .Where(entity => entity.ClrType.Namespace == typeof(Project).Namespace
                && entity.ClrType != typeof(ApplicationUser)))
        {
            foreach (var foreignKey in entity.GetForeignKeys())
            {
                foreignKey.DeleteBehavior = DeleteBehavior.NoAction;
            }
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        NormalizeGroupNames();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        NormalizeGroupNames();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void NormalizeGroupNames()
    {
        foreach (var entry in ChangeTracker.Entries<ProjectGroup>()
            .Where(entry => entry.State == EntityState.Added
                || (entry.State == EntityState.Modified && entry.Property(item => item.Name).IsModified)))
        {
            entry.Entity.NormalizedName = GroupNameRules.Normalize(entry.Entity.Name);
        }
    }
}
