using ReceiptChecker.Models;

namespace ReceiptChecker.Services;

/// <summary>
/// Hittar troliga dubbletter: kvitton från samma butik, samma datum och samma betalda belopp.
/// Om båda kvittona har klockslag måste de också ligga inom två minuter från varandra; två köp med
/// olika klockslag är alltså inte dubbletter. Kvitton utan datum jämförs inte.
/// </summary>
public static class DuplicateFinder
{
    private static readonly TimeSpan TimeTolerance = TimeSpan.FromMinutes(2);

    /// <summary>Id:n för alla kvitton som har minst en trolig dubblett.</summary>
    public static HashSet<string> Find(IEnumerable<Receipt> receipts)
    {
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        var groups = receipts
            .Where(receipt => receipt.ReceiptHash is not null && (receipt.EffectiveDate ?? receipt.Date) is not null)
            .GroupBy(receipt => (
                Store: receipt.Store.Trim().ToUpperInvariant(),
                Date: (receipt.EffectiveDate ?? receipt.Date)!.Value,
                Amount: receipt.Paid ?? receipt.ItemTotal));
        foreach (var group in groups)
        {
            var list = group.ToList();
            for (var i = 0; i < list.Count; i++)
                for (var j = i + 1; j < list.Count; j++)
                    if (SameTime(list[i].PurchaseTime, list[j].PurchaseTime))
                    {
                        duplicates.Add(list[i].ReceiptHash!);
                        duplicates.Add(list[j].ReceiptHash!);
                    }
        }
        return duplicates;
    }

    private static bool SameTime(TimeOnly? first, TimeOnly? second) =>
        first is not { } a || second is not { } b || (a > b ? a - b : b - a) <= TimeTolerance;
}
