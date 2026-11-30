using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class OrchestrationDbContext(DbContextOptions<OrchestrationDbContext> options) : DbContext(options)
{
    public DbSet<ProjectRecord> Projects => Set<ProjectRecord>();
    public DbSet<AgentProfileRecord> AgentProfiles => Set<AgentProfileRecord>();
    public DbSet<RuntimeSettingsRecord> RuntimeSettings => Set<RuntimeSettingsRecord>();
    public DbSet<TaskRecord> Tasks => Set<TaskRecord>();
    public DbSet<TaskInputRecord> TaskInputs => Set<TaskInputRecord>();
    public DbSet<RunRecord> Runs => Set<RunRecord>();
    public DbSet<WorkItemRecord> WorkItems => Set<WorkItemRecord>();
    public DbSet<WorkspaceRecord> Workspaces => Set<WorkspaceRecord>();
    public DbSet<TaskEventRecord> Events => Set<TaskEventRecord>();
    public DbSet<ArtifactRecord> Artifacts => Set<ArtifactRecord>();
    public DbSet<AttachmentRecord> Attachments => Set<AttachmentRecord>();
    public DbSet<RunnerRecord> Runners => Set<RunnerRecord>();
    public DbSet<MutationReceipt> MutationReceipts => Set<MutationReceipt>();
    public DbSet<NumberSequence> NumberSequences => Set<NumberSequence>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<ProjectRecord>().ToTable("Projects");
        model.Entity<AgentProfileRecord>().ToTable("AgentProfiles");
        model.Entity<RuntimeSettingsRecord>().ToTable("RuntimeSettings", t => t.HasCheckConstraint("CK_RuntimeSettings_Singleton", "Id = 1"));
        model.Entity<TaskRecord>().ToTable("Tasks").HasIndex(x => x.DisplayNumber).IsUnique();
        model.Entity<TaskRecord>().HasIndex(x => new { x.ProjectId, x.Status, x.CreatedAtUtc });
        model.Entity<TaskRecord>().HasOne<ProjectRecord>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<TaskInputRecord>().ToTable("TaskInputs").HasIndex(x => x.OperationId).IsUnique();
        model.Entity<TaskInputRecord>().HasIndex(x => new { x.TaskId, x.CreatedAtUtc });
        model.Entity<TaskInputRecord>().HasOne<TaskRecord>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<RunRecord>().ToTable("Runs").HasIndex(x => new { x.TaskId, x.StartedAtUtc });
        model.Entity<RunRecord>().HasOne<TaskRecord>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<RunRecord>().HasOne<AgentProfileRecord>().WithMany().HasForeignKey(x => x.AgentProfileId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<WorkItemRecord>().ToTable("WorkItems").HasIndex(x => x.IdempotencyKey).IsUnique();
        model.Entity<WorkItemRecord>().HasIndex(x => new { x.Status, x.AvailableAtUtc });
        model.Entity<WorkItemRecord>().HasIndex(x => x.LeaseExpiresAtUtc);
        model.Entity<WorkItemRecord>().HasOne<TaskRecord>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<WorkItemRecord>().HasOne<AgentProfileRecord>().WithMany().HasForeignKey(x => x.AgentProfileId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<WorkItemRecord>().HasOne<ProjectRecord>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<WorkspaceRecord>().ToTable("Workspaces").HasIndex(x => new { x.TaskId, x.Generation }).IsUnique();
        model.Entity<WorkspaceRecord>().HasOne<TaskRecord>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<TaskEventRecord>().ToTable("TaskEvents").HasKey(x => x.EventId);
        model.Entity<TaskEventRecord>().HasIndex(x => x.SourceEventId).IsUnique();
        model.Entity<TaskEventRecord>().HasIndex(x => new { x.TaskId, x.EventId });
        model.Entity<TaskEventRecord>().HasOne<TaskRecord>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<TaskEventRecord>().HasOne<WorkItemRecord>().WithMany().HasForeignKey(x => x.WorkItemId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<ArtifactRecord>().ToTable("Artifacts").HasIndex(x => new { x.TaskId, x.RunId });
        model.Entity<ArtifactRecord>().HasOne<TaskRecord>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<ArtifactRecord>().HasOne<RunRecord>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<AttachmentRecord>().ToTable("Attachments").HasOne<TaskRecord>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<RunnerRecord>().ToTable("Runners");
        model.Entity<MutationReceipt>().ToTable("MutationReceipts");
        model.Entity<NumberSequence>().ToTable("NumberSequences");
        var utc = new ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        foreach (var entity in model.Model.GetEntityTypes())
        {
            if (typeof(VersionedRecord).IsAssignableFrom(entity.ClrType))
                model.Entity(entity.ClrType).Property(nameof(VersionedRecord.Version)).IsConcurrencyToken();
            foreach (var property in entity.GetProperties())
            {
                if (property.ClrType == typeof(DateTimeOffset) || property.ClrType == typeof(DateTimeOffset?)) property.SetValueConverter(utc);
                if (property.ClrType.IsEnum) property.SetValueConverter(new EnumToStringConverterFactory().Create(property.ClrType));
            }
        }
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries<VersionedRecord>())
            if (entry.State == EntityState.Modified)
            {
                if (entry.Entity is AgentProfileRecord && entry.Properties.Where(x => x.IsModified).All(x => x.Metadata.Name == nameof(AgentProfileRecord.LastProbeJson)))
                    continue;
                if (entry.Entity is ProjectRecord && entry.Properties.Where(x => x.IsModified).All(x => x.Metadata.Name == nameof(ProjectRecord.BranchCacheJson)))
                    continue;
                entry.Entity.Version = checked(entry.Property(x => x.Version).OriginalValue + 1);
            }
        return base.SaveChangesAsync(cancellationToken);
    }

    private sealed class EnumToStringConverterFactory
    {
        public ValueConverter Create(Type type) => (ValueConverter)Activator.CreateInstance(typeof(EnumToStringConverter<>).MakeGenericType(type), new object?[] { null })!;
    }
}
