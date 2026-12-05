using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EnglishLeadBot;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(LeadDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken);
        await AddColumnIfNeededAsync(db, "ConversationStage", "TEXT NOT NULL DEFAULT 'New'", cancellationToken);
        await AddColumnIfNeededAsync(db, "CalendlySent", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await AddColumnIfNeededAsync(db, "ManagerNotified", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
    }

    private static async Task AddColumnIfNeededAsync(LeadDbContext db, string name, string definition, CancellationToken cancellationToken)
    {
        try
        {
            var sql = name switch
            {
                "ConversationStage" => "ALTER TABLE Users ADD COLUMN ConversationStage TEXT NOT NULL DEFAULT 'New'",
                "CalendlySent" => "ALTER TABLE Users ADD COLUMN CalendlySent INTEGER NOT NULL DEFAULT 0",
                "ManagerNotified" => "ALTER TABLE Users ADD COLUMN ManagerNotified INTEGER NOT NULL DEFAULT 0",
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };

            await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1 && exception.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            // The database was created by the current schema or upgraded previously.
        }
    }
}
