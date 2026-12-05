using Microsoft.EntityFrameworkCore;

namespace EnglishLeadBot;

public sealed class LeadDbContext(DbContextOptions<LeadDbContext> options) : DbContext(options)
{
    public DbSet<LeadUser> Users => Set<LeadUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LeadUser>(entity =>
        {
            entity.HasIndex(user => user.TelegramUserId).IsUnique();
            entity.Property(user => user.FirstName).HasMaxLength(256);
            entity.Property(user => user.Username).HasMaxLength(256);
            entity.Property(user => user.ConversationStage).HasConversion<string>();
        });
    }
}

public sealed class LeadUser
{
    public int Id { get; set; }
    public long TelegramUserId { get; set; }
    public string? Username { get; set; }
    public string FirstName { get; set; } = "";
    public string? RawText { get; set; }
    public string? StatedLevel { get; set; }
    public string? EstimatedLevel { get; set; }
    public string? Experience { get; set; }
    public string? Goal { get; set; }
    public string? Notes { get; set; }
    public ConversationStage ConversationStage { get; set; } = ConversationStage.New;
    public bool CalendlySent { get; set; }
    public bool ManagerNotified { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public enum ConversationStage
{
    New,
    WaitingForLeadInfo,
    Completed,
    WaitingForClarification
}
