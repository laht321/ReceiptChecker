using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReceiptChecker.Models;

namespace ReceiptChecker.Services;

public sealed class ReceiptStore
{
    private readonly string connectionString;

    public ReceiptStore(IConfiguration configuration)
    {
        var path = configuration["ReceiptDatabasePath"];
        if (string.IsNullOrWhiteSpace(path))
            // Behåll den befintliga sökvägen så att tidigare sparade kvitton fortsätter vara tillgängliga.
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReceiptChecker", "receipts.db");

        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
    }

    public async Task InitializeAsync()
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Receipts (
                PdfHash TEXT PRIMARY KEY NOT NULL,
                ReceiptJson TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS CategoryOverrides (
                ProductName TEXT PRIMARY KEY NOT NULL,
                Category TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync();

        // Kivra-kolumner läggs till i befintliga databaser. Kivra skapar en ny PDF vid varje hämtning,
        // så kvittots Kivra-nyckel (inte PDF-kontrollsumman) avgör om det redan är importerat.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(Receipts);";
            await using var reader = await info.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns.Add(reader.GetString(1));
        }
        await using var migrate = connection.CreateCommand();
        migrate.CommandText =
            (columns.Contains("KivraKey") ? "" : "ALTER TABLE Receipts ADD COLUMN KivraKey TEXT NULL;") +
            (columns.Contains("KivraPurchasedAt") ? "" : "ALTER TABLE Receipts ADD COLUMN KivraPurchasedAt TEXT NULL;") +
            "CREATE UNIQUE INDEX IF NOT EXISTS IX_Receipts_KivraKey ON Receipts (KivraKey) WHERE KivraKey IS NOT NULL;";
        await migrate.ExecuteNonQueryAsync();
    }

    /// <summary>Sparar ett kvitto. Returnerar false om PDF-kontrollsumman eller Kivra-nyckeln redan finns.</summary>
    public async Task<bool> AddAsync(string hash, Receipt receipt, CancellationToken cancellationToken,
        string? kivraKey = null, DateTimeOffset? kivraPurchasedAt = null)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Receipts (PdfHash, ReceiptJson, KivraKey, KivraPurchasedAt)
            VALUES ($hash, $receipt, $kivraKey, $kivraPurchasedAt) ON CONFLICT DO NOTHING;
            """;
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt));
        command.Parameters.AddWithValue("$kivraKey", (object?)kivraKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$kivraPurchasedAt",
            kivraPurchasedAt is { } at ? at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) : DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Kivra-nycklar för kvitton som redan är importerade.</summary>
    public async Task<HashSet<string>> GetKivraKeysAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT KivraKey FROM Receipts WHERE KivraKey IS NOT NULL;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken)) keys.Add(reader.GetString(0));
        return keys;
    }

    /// <summary>Inköpstiden (UTC) för det senaste importerade Kivra-kvittot, eller null om inget finns.</summary>
    public async Task<DateTimeOffset?> GetLatestKivraPurchaseAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(KivraPurchasedAt) FROM Receipts WHERE KivraPurchasedAt IS NOT NULL;";
        return await command.ExecuteScalarAsync(cancellationToken) is string value &&
            DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var latest)
            ? latest.ToUniversalTime() : null;
    }

    public async Task<List<Receipt>> GetAllAsync(CancellationToken cancellationToken)
    {
        var overrides = await GetCategoryOverridesAsync(cancellationToken);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PdfHash, ReceiptJson FROM Receipts;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var receipts = new List<Receipt>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(reader.GetString(1))
                ?? throw new InvalidDataException("Ett sparat kvitto kunde inte läsas.");
            // Sparade kvitton uppdateras vid varje inläsning (återställd pant, aktuella kategorier,
            // användarval); den lagrade JSON-datan lämnas oförändrad.
            receipts.Add(ReceiptParser.RefreshSaved(receipt, overrides) with { ReceiptHash = reader.GetString(0) });
        }
        return receipts;
    }

    public async Task<bool> SetReceiptDateReviewAsync(string receiptHash, DateOnly? correctedDate, bool confirmedUnknown, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        string receiptJson;
        await using (var readCommand = connection.CreateCommand())
        {
            readCommand.Transaction = (SqliteTransaction)transaction;
            readCommand.CommandText = "SELECT ReceiptJson FROM Receipts WHERE PdfHash = $hash;";
            readCommand.Parameters.AddWithValue("$hash", receiptHash);
            var result = await readCommand.ExecuteScalarAsync(cancellationToken);
            if (result is not string json) return false;
            receiptJson = json;
        }

        var receipt = JsonSerializer.Deserialize<Receipt>(receiptJson)
            ?? throw new InvalidDataException("Ett sparat kvitto kunde inte läsas.");
        var updatedJson = JsonSerializer.Serialize(receipt with
        {
            CorrectedDate = correctedDate,
            DateReviewed = true,
            DateConfirmedUnknown = confirmedUnknown
        });

        await using var updateCommand = connection.CreateCommand();
        updateCommand.Transaction = (SqliteTransaction)transaction;
        updateCommand.CommandText = "UPDATE Receipts SET ReceiptJson = $receipt WHERE PdfHash = $hash;";
        updateCommand.Parameters.AddWithValue("$receipt", updatedJson);
        updateCommand.Parameters.AddWithValue("$hash", receiptHash);
        var updated = await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return updated == 1;
    }

    /// <summary>Kategorier som användaren valt, kopplade till produktens exakta tryckta namn.</summary>
    public async Task<Dictionary<string, string>> GetCategoryOverridesAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProductName, Category FROM CategoryOverrides;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
            overrides[reader.GetString(0)] = reader.GetString(1);
        return overrides;
    }

    /// <summary>Sparar en kategori för ett produktnamn eller tar bort valet om kategorin är null.</summary>
    public async Task SetCategoryOverrideAsync(string productName, string? category, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        if (category is null)
        {
            command.CommandText = "DELETE FROM CategoryOverrides WHERE ProductName = $name;";
        }
        else
        {
            command.CommandText = """
                INSERT INTO CategoryOverrides (ProductName, Category) VALUES ($name, $category)
                ON CONFLICT(ProductName) DO UPDATE SET Category = excluded.Category;
                """;
            command.Parameters.AddWithValue("$category", category);
        }
        command.Parameters.AddWithValue("$name", productName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
