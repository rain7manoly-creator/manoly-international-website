using Microsoft.EntityFrameworkCore;
using ManolyWarehouse.Domain.Entities;
using ManolyWarehouse.Infrastructure.Persistence;

namespace ManolyWarehouse.Application.Services;

/// <summary>
/// Puts every product that isn't counted in any stock yet into one, so the stock covers the whole warehouse.
/// Metro / SH / screws / Kent / Smirdex go to their own lines (StockMatcher); everything else gets its own
/// line in a stock chosen by its name: a stock the team already made whose words are all in the product's
/// name (e.g. «مفصلات SH», «سحابات ديماكس»), else a family below (مفصلات، سحابات، اكسسوارات مطبخ…),
/// else «منتجات أخرى». A line always equals what its product has on the shelves + in Area Z.
/// </summary>
public static class StockAutoConnect
{
    /// <summary>Families, in order: the first whose words appear in the name wins.</summary>
    private static readonly (string Group, string[] Words)[] Families =
    {
        ("سلال النفايات والغسيل", new[] { "سلهنفايات", "سلالنفايات", "سلهغسيل", "سلالغسيل" }),
        ("مفصلات", new[] { "مفصل" }),
        ("سحابات", new[] { "سحاب", "سكه", "سكك", "t409", "t909", "t926", "t802", "rail", "door", "جسرباب", "بابمخفي" }),
        ("مقابض وتيكتاك", new[] { "مقبض", "مقابض", "يدماسوره", "تيكتاك", "tiktak", "تكتاك" }),
        ("اكسسوارات مطبخ", new[] { "سوبرماركت", "منظفات", "صحون", "صفايه", "فاصولي", "خضره", "سلهقش", "سلالقش", "كونسيبتا",
                                    "رفجرار", "جنبجرار", "قناني", "سكاكين", "معالق", "سوبرماجيك", "سومرماجيك", "زاويه", "بهارات",
                                    "مطبخ", "مجلى", "اصنصير", "تخاميل", "رفالمنيوم" }),
        ("اكسسوارات خزائن", new[] { "زرافيل", "زرفيل", "علاق", "خزنه", "تريس", "مرايه", "احذيه", "بنطلون", "خزانه", "تعليق", "ثياب",
                                     "مجوهرات", "ساعات", "شالات", "جزادين", "مكوى", "ربطهعنق", "قشط", "مرايا", "مراه", "مواسير",
                                     "ماسوره", "صندوقاكسسوارات" }),
        ("جكات", new[] { "جك", "سرفيتو", "servetto", "اتشكيه", "hk" }),
        ("فرد رش ودبابيس", new[] { "فردرش", "فرد", "دبابيس", "مسامير", "كمبروسر" }),
        ("براغي", new[] { "براغي", "برغي" }),
        ("كنت أخرى", new[] { "كنت" }),
        ("لاصق وشريط", new[] { "لاصق", "شريط", "ورقحراري", "غراء", "سيليكون", "سليكون" }),
        ("زجاج وبروفيلات", new[] { "زجاج", "بروفيل" }),
        ("عدد ومناشير", new[] { "منشار", "مناشير", "ريشه", "دريل" }),
        ("اضاءه", new[] { "led", "ليد", "اضاءه", "لمبه", "سبوت" }),
    };
    public const string OtherGroup = "منتجات أخرى";

    public static string Norm(string t) => (t ?? "").ToLowerInvariant()
        .Replace("أ", "ا").Replace("إ", "ا").Replace("آ", "ا").Replace("ة", "ه").Replace("ى", "ي")
        .Replace(" ", "").Replace("_", "").Replace("-", "");

    /// <summary>Which stock a product name belongs to: an existing stock's name, or a family, or «منتجات أخرى».</summary>
    public static string GroupFor(string productName, IEnumerable<StockGroup> existing)
    {
        var n = Norm(productName);
        // A stock the team made: every word of its name in the product's name («سحابات» also matches «سحاب»)
        foreach (var g in existing.OrderByDescending(g => g.Name.Length))
        {
            var words = g.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Norm).Where(w => w.Length >= 2).ToList();
            if (words.Count == 0 || g.Name == OtherGroup) continue;
            bool Has(string w) => n.Contains(w) || (w.EndsWith("ات") && w.Length > 4 && n.Contains(w[..^2]));
            if (words.All(Has)) return g.Name;
        }
        foreach (var (group, words) in Families)
            if (words.Any(w => n.Contains(Norm(w)))) return group;
        if (productName.TrimStart().StartsWith("يد ")) return "مقابض وتيكتاك";
        return OtherGroup;
    }

    /// <summary>
    /// Connects products that aren't in a stock yet. productIds = only these (e.g. a product just created);
    /// null = every product on the shelves or in Area Z. Returns (lines made, products connected).
    /// </summary>
    public static async Task<(int Lines, int Products, Dictionary<string, int> PerGroup)> ConnectAsync(
        AppDbContext db, IReadOnlyCollection<int>? productIds = null, CancellationToken ct = default)
    {
        var q = db.Products.Where(p => p.StockItemId == null);
        q = productIds != null
            ? q.Where(p => productIds.Contains(p.Id))
            : q.Where(p => db.ShelfInventory.Any(si => si.ProductId == p.Id) || db.AreaZInventory.Any(a => a.ProductId == p.Id && !a.IsDispatched));
        var products = await q.OrderBy(p => p.Name).ToListAsync(ct);
        var perGroup = new Dictionary<string, int>();
        if (products.Count == 0) return (0, 0, perGroup);

        // 1. Metro / SH / screws / Kent / Smirdex lines, by name
        var matchable = await db.StockItems.Where(s => s.QtyText == null && StockService.WarehouseFamilies.Contains(s.Family)).ToListAsync(ct);
        var rest = new List<Product>();
        foreach (var p in products)
        {
            var line = StockMatcher.Match(p.Name, matchable);
            if (line != null) { p.LinkStock(line.Id, "auto"); Count(perGroup, StockService.BuiltInFamilyNames.GetValueOrDefault(line.Family, line.Family)); }
            else rest.Add(p);
        }
        await db.SaveChangesAsync(ct);

        // 2. Everything else: a line of its own in the stock its name belongs to
        var groups = await db.StockGroups.ToListAsync(ct);
        var sort = await db.StockItems.MaxAsync(s => (int?)s.SortOrder, ct) ?? 0;
        var made = 0;
        foreach (var p in rest)
        {
            var groupName = GroupFor(p.Name, groups);
            var group = groups.FirstOrDefault(g => g.Name == groupName);
            if (group == null)
            {
                group = StockGroup.Create(groupName, false, (groups.Max(g => (int?)g.SortOrder) ?? 0) + 1);
                db.StockGroups.Add(group);
                await db.SaveChangesAsync(ct);
                groups.Add(group);
            }
            var family = group.Key;
            var line = await db.StockItems.FirstOrDefaultAsync(s => s.Family == family && s.Name == p.Name.Trim(), ct);
            if (line == null)
            {
                line = StockItem.Create(family, p.Name.Trim(), null, null, null, null, ++sort, null, null, null, null, null, 0, null, null);
                db.StockItems.Add(line);
                await db.SaveChangesAsync(ct);
                made++;
            }
            p.LinkStock(line.Id, "auto");
            Count(perGroup, group.Name);
        }
        await db.SaveChangesAsync(ct);
        await StockService.ReloadGroupsAsync(db, ct);

        // 3. Every line it touched = shelves + Area Z (pieces, or cartons for carton stocks)
        var touched = products.Where(p => p.StockItemId != null).Select(p => p.StockItemId!.Value).Distinct().ToList();
        foreach (var line in await db.StockItems.Where(s => touched.Contains(s.Id)).ToListAsync(ct))
        {
            var cartons = StockItem.CountsInCartons(line.Family);
            var shelf = await db.ShelfInventory.Where(si => si.Product.StockItemId == line.Id)
                .SumAsync(si => (int?)(cartons ? si.BundleCount : si.BundleCount * si.UnitsPerBundle), ct) ?? 0;
            var z = await db.AreaZInventory.Where(a => !a.IsDispatched && a.Product.StockItemId == line.Id)
                .SumAsync(a => (int?)(cartons ? a.BundleCount : a.BundleCount * a.UnitsPerBundle), ct) ?? 0;
            var before = line.Total;
            if (before == shelf + z) continue;
            line.SetValues(line.Family is "metro" or "sh" ? shelf + z : line.Warehouse, null, line.Ordered, line.OnWay, shelf + z, "auto");
            db.StockMovements.Add(StockMovement.Create(line, shelf + z - (before ?? 0), before, shelf + z, "رُبط بمنتجه — من الرفوف و Area Z", null, "تلقائي"));
        }
        await db.SaveChangesAsync(ct);
        return (made, products.Count, perGroup);
    }

    private static void Count(Dictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;
}
