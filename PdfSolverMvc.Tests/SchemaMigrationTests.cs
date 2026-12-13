using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PdfSolverMvc.Data;
using Xunit;

namespace PdfSolverMvc.Tests;

public class SchemaMigrationTests : IDisposable
{
    private readonly string _tempDir;

    public SchemaMigrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PdfSolverSchemaTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Entries);

        public void Dispose() { }

        private sealed class CapturingLogger(List<(LogLevel Level, EventId EventId, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                entries.Add((logLevel, eventId, formatter(state, exception)));
            }
        }
    }

    [Fact]
    public void EnsurePdfDocumentsColumns_AddsMissingColumnsOnce_AndDoesNotLogErrorsOnRepeat()
    {
        var dbPath = Path.Combine(_tempDir, "legacy.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        using (var seedConn = new SqliteConnection(connectionString))
        {
            seedConn.Open();
            using var cmd = seedConn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE ""PdfDocuments"" (
                    ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    ""OriginalFileName"" TEXT NOT NULL,
                    ""StoredFileName"" TEXT NOT NULL,
                    ""FileSizeBytes"" INTEGER NOT NULL,
                    ""PageCount"" INTEGER NOT NULL,
                    ""ExtractionMethod"" TEXT NOT NULL,
                    ""Status"" TEXT NOT NULL,
                    ""UploadedAtUtc"" TEXT NOT NULL,
                    ""RawExtractedText"" TEXT NOT NULL,
                    ""PageTextsJson"" TEXT NOT NULL
                );";
            cmd.ExecuteNonQuery();
        }

        var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(loggerProvider).SetMinimumLevel(LogLevel.Information));

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .UseLoggerFactory(loggerFactory)
            .Options;

        using (var db = new AppDbContext(options))
        {
            Program.EnsurePdfDocumentsColumns(db);
            Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
        }

        Assert.DoesNotContain(loggerProvider.Entries, e => e.Level >= LogLevel.Error);
        var firstPassAlters = loggerProvider.Entries.Count(e => e.Message.Contains("ALTER TABLE \"PdfDocuments\"", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(7, firstPassAlters);

        // Verify column definitions and defaults
        var columnInfo = new Dictionary<string, (string Type, int NotNull, string? DefaultValue)>(StringComparer.OrdinalIgnoreCase);
        using (var verifyConn = new SqliteConnection(connectionString))
        {
            verifyConn.Open();
            using var cmd = verifyConn.CreateCommand();
            cmd.CommandText = @"PRAGMA table_info(""PdfDocuments"");";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(reader.GetOrdinal("name"));
                var type = reader.GetString(reader.GetOrdinal("type"));
                var notNull = reader.GetInt32(reader.GetOrdinal("notnull"));
                var dflt = reader.IsDBNull(reader.GetOrdinal("dflt_value"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("dflt_value"));
                columnInfo[name] = (type, notNull, dflt);
            }
        }

        Assert.Equal(("INTEGER", 1, "2"), columnInfo["Mode"]);
        Assert.Equal(("TEXT", 0, null), columnInfo["ActiveGeminiModel"]);
        Assert.Equal(("TEXT", 1, "'Local (PdfPig)'"), columnInfo["ModelUsed"]);
        Assert.Equal(("INTEGER", 1, "0"), columnInfo["InputTokens"]);
        Assert.Equal(("INTEGER", 1, "0"), columnInfo["OutputTokens"]);
        Assert.Equal(("INTEGER", 1, "0"), columnInfo["ThinkingTokens"]);
        Assert.Equal(("INTEGER", 1, "0"), columnInfo["TotalTokens"]);

        // Second pass: all columns exist, so zero ALTER TABLE statements and zero errors should be logged
        loggerProvider.Entries.Clear();
        using (var db = new AppDbContext(options))
        {
            Program.EnsurePdfDocumentsColumns(db);
            Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
        }

        Assert.DoesNotContain(loggerProvider.Entries, e => e.Level >= LogLevel.Error);
        Assert.DoesNotContain(loggerProvider.Entries, e => e.Message.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EnsurePdfDocumentsColumns_ChecksColumnsCaseInsensitively_AndSkipsExisting()
    {
        var dbPath = Path.Combine(_tempDir, "case_test.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        using (var seedConn = new SqliteConnection(connectionString))
        {
            seedConn.Open();
            using var cmd = seedConn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE ""PdfDocuments"" (
                    ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    ""mode"" INTEGER NOT NULL DEFAULT 2,
                    ""activegeminimodel"" TEXT NULL,
                    ""MODELUSED"" TEXT NOT NULL DEFAULT 'Local (PdfPig)'
                );";
            cmd.ExecuteNonQuery();
        }

        var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(loggerProvider).SetMinimumLevel(LogLevel.Information));

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .UseLoggerFactory(loggerFactory)
            .Options;

        using (var db = new AppDbContext(options))
        {
            Program.EnsurePdfDocumentsColumns(db);

            Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
        }

        Assert.DoesNotContain(loggerProvider.Entries, e => e.Level >= LogLevel.Error);
        var alterCount = loggerProvider.Entries.Count(e => e.Message.Contains("ALTER TABLE \"PdfDocuments\"", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(4, alterCount);
    }
}

