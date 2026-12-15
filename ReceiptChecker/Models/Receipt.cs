using System.Text.Json.Serialization;

namespace ReceiptChecker.Models;

public sealed record ReceiptItem(string Name, string? ArticleNumber, decimal Quantity, string Unit,
    decimal Amount, string Category);

public sealed record Receipt(string FileName, string Store, DateOnly? Date, decimal? Paid,
    IReadOnlyList<ReceiptItem> Items, IReadOnlyList<string> Warnings)
{
    [JsonIgnore]
    public string? ReceiptHash { get; init; }
    public DateOnly? CorrectedDate { get; init; }
    public bool DateReviewed { get; init; }
    public bool DateConfirmedUnknown { get; init; }
    public DateOnly? EffectiveDate => !DateReviewed || DateConfirmedUnknown ? null : CorrectedDate ?? Date;
    public decimal ItemTotal => Items.Sum(item => item.Amount);
    public decimal Discounts => -Items.Where(item => item.Amount < 0 && item.Category == "Discounts").Sum(item => item.Amount);
    public bool IsReconciled => Paid.HasValue && Math.Abs(Paid.Value - ItemTotal) <= 0.01m;
}
