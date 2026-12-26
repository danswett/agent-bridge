using System.Text.Json.Nodes;

namespace AgentBridge.App.Core;

// Row registers for Your order (session-order-roaming.md §5; pwa/js/order-rows.js): a row's fractional key places it among
// the rows that have one, so a move on one device lands in the same place on another.
public static class OrderRows
{
    const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
    const int Max = 32;

    // A key strictly between lo ("" for none) and hi (null for none), in ordinal order; null if there is none of at most 32 digits.
    public static string? KeyBetween(string lo, string? hi)
    {
        if (hi is not null && string.CompareOrdinal(lo, hi) >= 0) { return null; }
        var output = "";
        for (var i = 0; i < Max; i++)
        {
            var x = i < lo.Length ? Digits.IndexOf(lo[i]) : 0;
            var y = hi is null ? 36 : i < hi.Length ? Digits.IndexOf(hi[i]) : 0;
            if (x < 0 || y < 0) { return null; }
            if (x == y) { output += Digits[x]; continue; }
            var mid = (x + y) / 2;
            if (mid > x) { return output + Digits[mid]; }
            output += Digits[x];
            hi = null;
        }
        return null;
    }

    // n keys evenly spread, in order, each three digits: room for 500 rows and inserts between them.
    public static string[] Spread(int n) => [.. Enumerable.Range(0, n).Select(i =>
    {
        var v = (i + 1) * 46656 / (n + 1);
        return $"{Digits[v / 1296 % 36]}{Digits[v / 36 % 36]}{Digits[v % 36]}";
    })];

    // The lists a merge state draws, from the lists this device has. Registered rows take the register's order and pin among
    // the slots such rows hold; unregistered rows keep their slots, and a registered row not seen here goes just before its
    // successor in the register order (or last).
    public static (List<string> Pinned, List<string> Order) ArrangeRows(JsonObject merge, IReadOnlyList<string> pinned, IReadOnlyList<string> order)
    {
        var rows = OrderMerge.OrderedRows(merge).Select(r => (Row: (string)r!["row"]!, Pinned: (bool)r["pinned"]!)).ToList();
        var pinOf = rows.ToDictionary(r => r.Row, r => r.Pinned, StringComparer.Ordinal);
        List<string> Fill(IEnumerable<string> local, bool want)
        {
            var target = rows.Where(r => r.Pinned == want).Select(r => r.Row).ToList();
            var here = local.ToHashSet(StringComparer.Ordinal);
            var output = new List<string>();
            var t = 0;
            foreach (var k in local)
            {
                if (!pinOf.ContainsKey(k)) { output.Add(k); continue; }
                while (t < target.Count && !here.Contains(target[t])) { output.Add(target[t++]); }
                if (t < target.Count) { output.Add(target[t++]); }
            }
            output.AddRange(target.Skip(t));
            return output;
        }
        IEnumerable<string> Stay(IEnumerable<string> list, bool want) => list.Where(k => !pinOf.TryGetValue(k, out var p) || p == want);
        var top = Fill(Stay(pinned, true), true);
        var pins = top.ToHashSet(StringComparer.Ordinal);
        return (top, Fill(Stay(order, false), false).Where(k => !pins.Contains(k)).ToList());
    }
}
