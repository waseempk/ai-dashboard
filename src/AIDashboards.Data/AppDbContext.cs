using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Data;

/// <summary>What a person may do. A higher role can do everything a lower one can.</summary>
public enum UserRole { Viewer, Editor, Admin }

public sealed class AppUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; }
    public bool Active { get; set; } = true;
    /// <summary>Changes when the password or role does, which ends the sessions signed in before.</summary>
    public string Stamp { get; set; } = "";
    /// <summary>This person's dashboard section names, in order.</summary>
    public string SectionsJson { get; set; } = "[]";
    /// <summary>The database this person is working with. Null means the first.</summary>
    public int? ConnectionId { get; set; }
}

/// <summary>A database an administrator lets a person use. Administrators need none: they may use all.</summary>
public sealed class ConnectionAccess
{
    public int UserId { get; set; }
    public int ConnectionId { get; set; }
}

/// <summary>A card on one person's dashboard, and where they put it.</summary>
public sealed class CardPlace
{
    public int Id { get; set; }
    public int CardId { get; set; }
    public int UserId { get; set; }
    public string Section { get; set; } = "";
    public int SortOrder { get; set; }
    /// <summary>The owner also shared the records and the query, not only the totals. Their own card always has them.</summary>
    public bool WithRows { get; set; }
}

public sealed class Connection
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string DbType { get; set; } = "";
    /// <summary>Encrypted. Never log or display.</summary>
    public string ProtectedSettings { get; set; } = "";
    public int FinancialYearStartMonth { get; set; } = 1;
    /// <summary>The business time zone, used to decide what "today" is. Empty means this computer's.</summary>
    public string TimeZone { get; set; } = "";
    /// <summary>The login can change data. Without this it can only read.</summary>
    public bool CanWrite { get; set; }
    /// <summary>The login can do anything on the whole server.</summary>
    public bool ServerAdministrator { get; set; }
    /// <summary>When the server was last asked what the login may do.</summary>
    public DateTime? RightsCheckedUtc { get; set; }
    /// <summary>How often cards refresh on their own. Zero means only when asked.</summary>
    public int RefreshMinutes { get; set; }
    /// <summary>Card ideas that were not shown, with the reason.</summary>
    public string LeftOutJson { get; set; } = "[]";
}

public sealed class AiSetting
{
    public int Id { get; set; }
    /// <summary>"claude" or "openai". One row each, so a key only ever goes to its own service.</summary>
    public string Provider { get; set; } = "claude";
    /// <summary>The provider in use.</summary>
    public bool Active { get; set; }
    public string Model { get; set; } = "";
    /// <summary>Encrypted. Never log or display.</summary>
    public string ProtectedApiKey { get; set; } = "";
    public bool Fallbacks { get; set; } = true;
}

/// <summary>What may be spent on AI in one calendar month. One row, or none without a limit.</summary>
public sealed class AiLimit
{
    public int Id { get; set; }
    public decimal Dollars { get; set; }
    /// <summary>How many requests of unknown cost are allowed: they failed, or the model has no known price.</summary>
    public int UnknownCost { get; set; }
}

/// <summary>One request to the AI, kept so the owner can see what was sent. Never holds the key.</summary>
public sealed class AiCall
{
    public int Id { get; set; }
    public int ConnectionId { get; set; }
    public DateTime Utc { get; set; }
    public string Purpose { get; set; } = "";
    public string RequestJson { get; set; } = "";
    public string Model { get; set; } = "";
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public string Outcome { get; set; } = "";
}

public enum AuditKind { SignIn, People, Sharing, Databases, Ai, Export }

/// <summary>Who did what and when. Never a password, a key or a value from a connected database.</summary>
public sealed class AuditEntry
{
    public int Id { get; set; }
    public DateTime Utc { get; set; }
    /// <summary>Null when a sign-in was tried with a name that does not exist.</summary>
    public int? UserId { get; set; }
    public string Who { get; set; } = "";
    public AuditKind Kind { get; set; }
    public string What { get; set; } = "";
    public int Times { get; set; } = 1;
}

/// <summary>What the owner told the app, so it is not asked again.</summary>
public sealed class Answer
{
    public int Id { get; set; }
    public int ConnectionId { get; set; }
    public string Topic { get; set; } = "";
    public string ObjectRef { get; set; } = "";
    public string AnswerJson { get; set; } = "";
}

/// <summary>Names, counts and dates from the last analysis. No rows and no values.</summary>
public sealed class SchemaSnapshot
{
    public int Id { get; set; }
    public int ConnectionId { get; set; }
    public DateTime TakenUtc { get; set; }
    public string SchemaJson { get; set; } = "";
    public string Fingerprint { get; set; } = "";
}

public enum CardState { Proposed, Confirmed, NeedsFix, CheckMe, Removed }

public sealed class Card
{
    public int Id { get; set; }
    public int ConnectionId { get; set; }
    public CardState State { get; set; }
    /// <summary>Who made it, or got it from an administrator. Only they can change it or share it.</summary>
    public int OwnerId { get; set; }
    public List<CardPlace> Places { get; set; } = [];
    /// <summary>The AI's proposal with its questions and the answers so far.</summary>
    public string? ReviewJson { get; set; }
    /// <summary>
    /// Set while an approved card is being edited: the same as <see cref="ReviewJson"/>, for the new version. The approved
    /// version stays on every dashboard until this one replaces it.
    /// </summary>
    public string? DraftReviewJson { get; set; }
    /// <summary>The codes a status column held when the owner said what they mean.</summary>
    public string? KnownValuesJson { get; set; }
    public List<CardVersion> Versions { get; set; } = [];
}

/// <summary>Never edited: a change adds a new version.</summary>
public sealed class CardVersion
{
    public int Id { get; set; }
    public int CardId { get; set; }
    public string DefinitionJson { get; set; } = "";
    public string RuleText { get; set; } = "";
    public DateTime ConfirmedUtc { get; set; }
}

public enum ResultStatus { Ok, NeedsFix, Failed }

public sealed class CardResultRow
{
    public int Id { get; set; }
    public int CardId { get; set; }
    public DateTime RefreshedUtc { get; set; }
    public ResultStatus Status { get; set; }
    /// <summary>Totals and chart points only, never detail rows.</summary>
    public string? ValuesJson { get; set; }
    public string? Message { get; set; }
    public int DurationMs { get; set; }
    /// <summary>The database answered, but this card's query took too long.</summary>
    public bool TimedOut { get; set; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<CardPlace> CardPlaces => Set<CardPlace>();
    public DbSet<Connection> Connections => Set<Connection>();
    public DbSet<ConnectionAccess> ConnectionAccess => Set<ConnectionAccess>();
    public DbSet<Card> Cards => Set<Card>();
    public DbSet<CardResultRow> Results => Set<CardResultRow>();
    public DbSet<SchemaSnapshot> Snapshots => Set<SchemaSnapshot>();
    public DbSet<AiSetting> AiSettings => Set<AiSetting>();
    public DbSet<AiCall> AiCalls => Set<AiCall>();
    public DbSet<AiLimit> AiLimits => Set<AiLimit>();
    public DbSet<Answer> Answers => Set<Answer>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Card>().HasOne<Connection>().WithMany().HasForeignKey(c => c.ConnectionId);
        model.Entity<CardResultRow>().HasOne<Card>().WithMany().HasForeignKey(r => r.CardId);
        model.Entity<SchemaSnapshot>().HasOne<Connection>().WithMany().HasForeignKey(s => s.ConnectionId);
        model.Entity<AiCall>().HasOne<Connection>().WithMany().HasForeignKey(c => c.ConnectionId);
        model.Entity<Answer>().HasOne<Connection>().WithMany().HasForeignKey(a => a.ConnectionId);
        model.Entity<CardResultRow>().HasIndex(r => new { r.CardId, r.RefreshedUtc });
        model.Entity<Card>().HasMany(c => c.Places).WithOne().HasForeignKey(p => p.CardId);
        model.Entity<CardPlace>().HasOne<AppUser>().WithMany().HasForeignKey(p => p.UserId);
        model.Entity<CardPlace>().HasIndex(p => new { p.UserId, p.CardId }).IsUnique();
        model.Entity<AuditEntry>().HasIndex(a => a.Utc);
        model.Entity<ConnectionAccess>().HasKey(a => new { a.UserId, a.ConnectionId });
        model.Entity<ConnectionAccess>().HasOne<AppUser>().WithMany().HasForeignKey(a => a.UserId);
        model.Entity<ConnectionAccess>().HasOne<Connection>().WithMany().HasForeignKey(a => a.ConnectionId);
        model.Entity<AppUser>().HasIndex(u => u.UserName).IsUnique();
    }
}
