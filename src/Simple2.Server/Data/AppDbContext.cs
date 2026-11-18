using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Simple2.Contracts;

namespace Simple2.Server.Data;

public sealed class AppUser : IdentityUser<Guid>;

public sealed class AccessGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Email { get; set; }
    public required string NormalizedEmail { get; set; }
    public Role Role { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class InitializationState
{
    public required string Name { get; set; }
}

public sealed class Conversation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerId { get; set; }
    public string Title { get; set; } = "New chat";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }
}

public sealed class Message
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConversationId { get; set; }
    public int Sequence { get; set; }
    public Guid ClientRequestId { get; set; }
    public MessageRole Role { get; set; }
    public required string Content { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string SourcesJson { get; set; } = "[]";
}

public sealed class Document
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public int Characters { get; set; }
    public required string EmbeddingModel { get; set; }
    public int VectorDimensions { get; set; }
    public List<Chunk> Chunks { get; set; } = [];
}

public sealed class Chunk
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DocumentId { get; set; }
    public int Ordinal { get; set; }
    public required string Text { get; set; }
    public required string VectorJson { get; set; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<AccessGrant> AccessGrants => Set<AccessGrant>();
    public DbSet<InitializationState> InitializationStates => Set<InitializationState>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<Chunk> Chunks => Set<Chunk>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder) =>
        builder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<AppUser>().HasIndex(x => x.NormalizedEmail).IsUnique();
        builder.Entity<AccessGrant>(b =>
        {
            b.HasIndex(x => x.NormalizedEmail).IsUnique();
            b.Property(x => x.Email).HasMaxLength(PublicLimits.MaximumEmailLength);
            b.Property(x => x.NormalizedEmail).HasMaxLength(PublicLimits.MaximumEmailLength);
            b.Property(x => x.Role).HasConversion<string>();
            b.ToTable(t => t.HasCheckConstraint("CK_AccessGrant_Role", "Role IN ('Regular','Admin')"));
        });
        builder.Entity<InitializationState>().HasKey(x => x.Name);
        builder.Entity<Conversation>(b =>
        {
            b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.OwnerId, x.UpdatedAt, x.Id });
            b.Property(x => x.Title).HasMaxLength(PublicLimits.MaximumConversationTitleLength);
            b.Property(x => x.Version).IsConcurrencyToken();
            b.ToTable(t => t.HasCheckConstraint("CK_Conversation_Version", "Version >= 0"));
        });
        builder.Entity<Message>(b =>
        {
            b.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.ConversationId, x.Sequence }).IsUnique();
            b.HasIndex(x => new { x.ConversationId, x.ClientRequestId, x.Role }).IsUnique();
            b.Property(x => x.Role).HasConversion<string>();
            b.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Message_Sequence", "Sequence > 0");
                t.HasCheckConstraint("CK_Message_PairRole", "(Role = 'User' AND Sequence % 2 = 1 AND SourcesJson = '[]') OR (Role = 'Assistant' AND Sequence % 2 = 0)");
            });
        });
        builder.Entity<Document>(b =>
        {
            b.Property(x => x.Name).HasMaxLength(PublicLimits.MaximumDocumentNameLength);
            b.HasIndex(x => new { x.AddedAt, x.Id });
            b.ToTable(t => t.HasCheckConstraint("CK_Document_Dimensions", "VectorDimensions > 0"));
            b.HasMany(x => x.Chunks).WithOne().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Chunk>().HasIndex(x => new { x.DocumentId, x.Ordinal }).IsUnique();
    }
}

public sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(
    value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
