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
            """;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> AddAsync(string hash, Receipt receipt, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Receipts (PdfHash, ReceiptJson) VALUES ($hash, $receipt) ON CONFLICT(PdfHash) DO NOTHING;";
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<List<Receipt>> GetAllAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ReceiptJson FROM Receipts;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var receipts = new List<Receipt>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(reader.GetString(0))
                ?? throw new InvalidDataException("A stored receipt could not be read.");
            // Saved receipts are refreshed on every load (recovered deposits, current categories);
            // the stored JSON is left unchanged.
            receipts.Add(ReceiptParser.RefreshSaved(receipt));
        }
        return receipts;
    }
}
