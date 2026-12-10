using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using ManolyWarehouse.Application.Interfaces;
using ManolyWarehouse.Domain.Entities;
using ManolyWarehouse.Domain.Exceptions;
using ManolyWarehouse.Infrastructure.Persistence;
using ManolyWarehouse.Infrastructure.Services;

namespace ManolyWarehouse.Application.Services;

// ─── View models ───────────────────────────────────────────────────────

public class StockItemDto
{
    public int Id { get; init; }
    public string Family { get; init; } = default!;
    public string Name { get; init; } = default!;
    public string? Color { get; init; }
    public string? Type { get; init; }
    public int? H { get; init; }
    public int? Len { get; init; }
    public int? Total { get; init; }
    public string? QtyText { get; init; }
    public int Linked { get; init; }
    public int? AlertAt { get; init; }

    /// <summary>Where the linked products are right now (same unit as the line: pieces, or cartons for screws/Kent/Smirdex).</summary>
    public int? Shelves { get; set; }
    /// <summary>Area Z, per warehouse inside it.</summary>
    public List<WhereQty> AreaZ { get; set; } = new();
}

public record WhereQty(string Name, int Qty);

public class StockPageViewModel
{
    public IReadOnlyList<StockItemDto> Items { get; init; } = Array.Empty<StockItemDto>();
    /// <summary>App products not linked to a stock line, with their shelf + Area Z bundles.</summary>
    public IReadOnlyList<ManolyWarehouse.Application.ViewModels.StockLookupRow> OtherProducts { get; init; }
        = Array.Empty<ManolyWarehouse.Application.ViewModels.StockLookupRow>();
}

public class StockItemDetailViewModel
{
    public StockItem Item { get; init; } = default!;
    public IReadOnlyList<(int Id, string Name)> LinkedProducts { get; init; } = Array.Empty<(int, string)>();
    public IReadOnlyList<StockMovement> Movements { get; init; } = Array.Empty<StockMovement>();
    /// <summary>Each shelf holding a linked product (code, qty in the line's unit).</summary>
    public IReadOnlyList<WhereQty> Shelves { get; init; } = Array.Empty<WhereQty>();
    public IReadOnlyList<WhereQty> AreaZ { get; init; } = Array.Empty<WhereQty>();
}

public interface IStockService
{
    Task<StockPageViewModel> GetPageAsync(CancellationToken ct = default);
    Task<StockItemDetailViewModel?> GetItemAsync(int id, CancellationToken ct = default);
    Task UpdateAsync(int id, int? warehouse, int? shops, int? ordered, int? onWay, int? total, string? note, CancellationToken ct = default);
    Task<IReadOnlyList<StockItemDto>> ListForLinkingAsync(CancellationToken ct = default);
    Task<StockItemDto?> GetLinkForProductAsync(int productId, CancellationToken ct = default);
    Task LinkProductAsync(int productId, int? stockItemId, CancellationToken ct = default);
    Task<byte[]> ExportExcelAsync(CancellationToken ct = default);
    Task<(int Linked, int Changed)> MatchNowAsync(CancellationToken ct = default);
    Task<StockCheckViewModel> GetCheckAsync(CancellationToken ct = default);
    /// <summary>From the check page: link to an existing line ("line:12") or create a new line ("new:metro").</summary>
    Task<string> ConnectProductAsync(int productId, string target, CancellationToken ct = default);
    Task<ConnectViewModel?> GetConnectAsync(int productId, CancellationToken ct = default);
    Task<LinkCandidatesViewModel?> GetLinkCandidatesAsync(int stockItemId, CancellationToken ct = default);
    Task<IReadOnlyList<AlertRow>> GetAlertsAsync(CancellationToken ct = default);
    Task<int> CountAlertsAsync(CancellationToken ct = default);
    /// <summary>Every item that can warn (warehouse lines/products and Area Z products), with its warning number — for the settings page.</summary>
    Task<IReadOnlyList<AlertRow>> GetAlertSettingsAsync(CancellationToken ct = default);
    Task SetAlertAsync(bool isLine, int id, int? alertAt, CancellationToken ct = default);
    Task<int?> GetProductAlertAtAsync(int productId, CancellationToken ct = default);
    Task SetAreaZAlertAsync(int productId, int? at, CancellationToken ct = default);
    Task<int> SetAreaZAlertForWarehouseAsync(int warehouseId, int? at, CancellationToken ct = default);
    Task<string> CreateGroupAsync(string name, bool inCartons, string? lines, CancellationToken ct = default);
    Task UpdateGroupAsync(string family, string name, bool inCartons, CancellationToken ct = default);
    Task DeleteGroupAsync(string family, CancellationToken ct = default);
    Task<int> AddLinesAsync(string family, string lines, CancellationToken ct = default);
    Task RenameLineAsync(int id, string name, CancellationToken ct = default);
    /// <summary>Move a line into another stock; its products take that stock's usual category. Returns (old family, products recategorised).</summary>
    Task<(string From, int Recategorised)> MoveLineAsync(int id, string family, CancellationToken ct = default);
    Task<string> DeleteLineAsync(int id, CancellationToken ct = default);
}

/// <summary>One item on the notifications page.</summary>
public record AlertRow(bool IsLine, int Id, string Group, string Name, int Qty, int? AlertAt, string Unit, bool AreaZ = false, bool Wood = false)
{
    public bool IsOut => Qty <= 0;
}

public class ConnectViewModel
{
    public int ProductId { get; init; }
    public string ProductName { get; init; } = default!;
    public string Where { get; init; } = "";
    public int? CurrentId { get; init; }
    public int? SuggestedId { get; init; }
    public string? GuessFamily { get; init; }
    public IReadOnlyList<StockItemDto> Lines { get; init; } = Array.Empty<StockItemDto>();
}

public class LinkCandidatesViewModel
{
    public StockItem Item { get; init; } = default!;
    /// <summary>(Id, Name, Where, LinkedTo) — unlinked products in the warehouse first.</summary>
    public IReadOnlyList<(int Id, string Name, string Where, string? LinkedTo)> Products { get; init; } = Array.Empty<(int, string, string, string?)>();
}

public class StockService : IStockService
{
    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IActivityLogService _activityLog;

    public StockService(AppDbContext db, ICurrentUserService currentUser, IActivityLogService activityLog)
    {
        _db = db;
        _currentUser = currentUser;
        _activityLog = activityLog;
    }

    public static readonly IReadOnlyDictionary<string, string> BuiltInFamilyNames = new Dictionary<string, string>
    {
        ["metro"] = "جرار ميترو", ["metro-tandem"] = "سحاب ميترو تندم", ["metro-code"] = "ميترو — أكواد G",
        ["sh"] = "جرار SH", ["screws"] = "براغي اتيكو", ["kent"] = "الكنت", ["smirdex"] = "سميردكس"
    };

    /// <summary>Built-in groups plus the ones created in the app (key "g{id}").</summary>
    public static IReadOnlyDictionary<string, string> FamilyNames
    {
        get
        {
            var all = new Dictionary<string, string>(BuiltInFamilyNames);
            foreach (var (k, g) in StockGroupRegistry.Groups) all[k] = g.Name;
            return all;
        }
    }

    /// <summary>Groups a new line can be created in: the built-in ones, then the created ones.</summary>
    public static IReadOnlyList<string> NewLineFamilies =>
        new[] { "metro", "sh", "screws", "kent", "smirdex" }.Concat(StockGroupRegistry.Groups.Keys).ToList();

    public static async Task ReloadGroupsAsync(AppDbContext db, CancellationToken ct = default) =>
        StockGroupRegistry.Load(await db.StockGroups.AsNoTracking().ToListAsync(ct));

    // ── Created stock groups (e.g. مفصلات SH) ─────────────────────────────

    public async Task<string> CreateGroupAsync(string name, bool inCartons, string? lines, CancellationToken ct = default)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new DomainException("اكتب اسم المخزون.");
        if (BuiltInFamilyNames.Values.Any(v => v == name) || await _db.StockGroups.AnyAsync(g => g.Name == name, ct))
            throw new DomainException("يوجد مخزون بهذا الاسم.");
        var sort = (await _db.StockGroups.MaxAsync(g => (int?)g.SortOrder, ct) ?? 0) + 1;
        var group = StockGroup.Create(name, inCartons, sort);
        _db.StockGroups.Add(group);
        await _db.SaveChangesAsync(ct);
        await ReloadGroupsAsync(_db, ct);
        if (!string.IsNullOrWhiteSpace(lines)) await AddLinesAsync(group.Key, lines, ct);
        return group.Key;
    }

    public async Task UpdateGroupAsync(string family, string name, bool inCartons, CancellationToken ct = default)
    {
        var group = await FindGroupAsync(family, ct);
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new DomainException("اكتب اسم المخزون.");
        if (BuiltInFamilyNames.Values.Any(v => v == name) || await _db.StockGroups.AnyAsync(g => g.Name == name && g.Id != group.Id, ct))
            throw new DomainException("يوجد مخزون بهذا الاسم.");
        if (group.InCartons != inCartons && await _db.Products.AnyAsync(p => p.StockItem != null && p.StockItem.Family == family, ct))
            throw new DomainException("لا يمكن تغيير الوحدة بعد ربط منتجات بهذا المخزون.");
        group.Update(name, inCartons);
        await _db.SaveChangesAsync(ct);
        await ReloadGroupsAsync(_db, ct);
    }

    public async Task DeleteGroupAsync(string family, CancellationToken ct = default)
    {
        var group = await FindGroupAsync(family, ct);
        // Its lines go with it; their products stay on the shelves / in Area Z, just unlinked
        var lines = await _db.StockItems.Where(s => s.Family == family).ToListAsync(ct);
        var ids = lines.Select(l => l.Id).ToList();
        foreach (var p in await _db.Products.Where(p => p.StockItemId != null && ids.Contains(p.StockItemId.Value)).ToListAsync(ct))
            p.LinkStock(null, _currentUser.UserId ?? "admin");
        _db.StockItems.RemoveRange(lines);
        _db.StockGroups.Remove(group);
        await _db.SaveChangesAsync(ct);
        await ReloadGroupsAsync(_db, ct);
    }

    /// <summary>Adds one line per text line (blank lines and names already in the group are skipped).</summary>
    public async Task<int> AddLinesAsync(string family, string lines, CancellationToken ct = default)
    {
        if (!NewLineFamilies.Contains(family)) throw new DomainException("المخزون غير موجود.");
        var userId = _currentUser.UserId ?? throw new InvalidOperationException("No authenticated user in context.");
        var existing = (await _db.StockItems.Where(s => s.Family == family).Select(s => s.Name).ToListAsync(ct)).ToHashSet();
        var sort = (await _db.StockItems.MaxAsync(s => (int?)s.SortOrder, ct) ?? 0);
        var added = 0;
        foreach (var raw in (lines ?? "").Split('\n'))
        {
            var n = raw.Trim();
            if (n.Length == 0 || !existing.Add(n)) continue;
            if (n.Length > 200) n = n[..200];
            var line = StockItem.Create(family, n, null, StockGroupRegistry.IsCustom(family) ? null : "أخرى", null, null, ++sort,
                null, family is "metro" or "sh" ? 0 : null, null, null, null, 0, null, null);
            _db.StockItems.Add(line);
            added++;
        }
        if (added == 0) throw new DomainException("اكتب اسم سطر جديد واحد على الأقل.");
        await _db.SaveChangesAsync(ct);
        return added;
    }

    /// <summary>Lines in a created group can be renamed or deleted (deleted only when nothing is linked).</summary>
    public async Task RenameLineAsync(int id, string name, CancellationToken ct = default)
    {
        var line = await _db.StockItems.FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw new DomainException("السطر غير موجود.");
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new DomainException("اكتب الاسم.");
        line.Rename(name.Length > 200 ? name[..200] : name);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<(string From, int Recategorised)> MoveLineAsync(int id, string family, CancellationToken ct = default)
    {
        var line = await _db.StockItems.FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw new DomainException("السطر غير موجود.");
        if (!NewLineFamilies.Contains(family)) throw new DomainException("اختر مخزوناً.");
        var from = line.Family;
        if (from == family) return (from, 0);
        var sort = (await _db.StockItems.Where(s => s.Family == family).MaxAsync(s => (int?)s.SortOrder, ct) ?? 0) + 1;
        line.MoveToFamily(family, sort);
        if (line.Color != null) line.SetColor(null);   // listed by name in the new stock

        // its products take the category most products of that stock already use
        var targetIds = await _db.StockItems.Where(s => s.Family == family && s.Id != id).Select(s => s.Id).ToListAsync(ct);
        var cat = await _db.Products.Where(p => p.StockItemId != null && targetIds.Contains(p.StockItemId.Value))
            .GroupBy(p => p.CategoryId).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefaultAsync(ct);
        var by = _currentUser.UserId ?? "admin";
        var recat = 0;
        foreach (var p in await _db.Products.Where(p => p.StockItemId == id).ToListAsync(ct))
            if (cat != null && p.CategoryId != cat) { p.Update(p.Name, cat.Value, by); recat++; }

        // pieces ↔ cartons: count again from the shelves and Area Z
        if (StockItem.CountsInCartons(from) != StockItem.CountsInCartons(family) && await _db.Products.AnyAsync(p => p.StockItemId == id, ct))
        {
            await _db.SaveChangesAsync(ct);
            var cartons = StockItem.CountsInCartons(family);
            var shelf = await _db.ShelfInventory.Where(si => si.Product.StockItemId == id)
                .SumAsync(si => (int?)(cartons ? si.BundleCount : si.BundleCount * si.UnitsPerBundle), ct) ?? 0;
            var z = await _db.AreaZInventory.Where(a => !a.IsDispatched && a.Product.StockItemId == id)
                .SumAsync(a => (int?)(cartons ? a.BundleCount : a.BundleCount * a.UnitsPerBundle), ct) ?? 0;
            var before = line.Total;
            line.SetValues(family is "metro" or "sh" ? shelf + z : line.Warehouse, null, line.Ordered, line.OnWay, shelf + z, by);
            if (before != shelf + z)
                _db.StockMovements.Add(StockMovement.Create(line, shelf + z - (before ?? 0), before, shelf + z,
                    cartons ? "نُقل إلى مخزون يُعدّ بالكرتونة" : "نُقل إلى مخزون يُعدّ بالحبة", null, by));
        }
        await _db.SaveChangesAsync(ct);
        return (from, recat);
    }

    public async Task<string> DeleteLineAsync(int id, CancellationToken ct = default)
    {
        var line = await _db.StockItems.FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw new DomainException("السطر غير موجود.");
        // Its products stay on the shelves / in Area Z, just no longer counted in this line
        foreach (var p in await _db.Products.Where(p => p.StockItemId == id).ToListAsync(ct))
            p.LinkStock(null, _currentUser.UserId ?? "admin");
        _db.StockItems.Remove(line);
        await _db.SaveChangesAsync(ct);
        return line.Family;
    }

    private async Task<StockGroup> FindGroupAsync(string family, CancellationToken ct)
    {
        var id = family.StartsWith('g') && int.TryParse(family[1..], out var i) ? i : 0;
        return await _db.StockGroups.FirstOrDefaultAsync(g => g.Id == id, ct) ?? throw new DomainException("المخزون غير موجود.");
    }

    private IQueryable<StockItemDto> Dtos() => _db.StockItems.AsNoTracking()
        .OrderBy(s => s.SortOrder)
        .Select(s => new StockItemDto
        {
            Id = s.Id, Family = s.Family, Name = s.Name, Color = s.Color, Type = s.DrawerType,
            H = s.Height, Len = s.Length, Total = s.Total, QtyText = s.QtyText, AlertAt = s.AlertAt,
            Linked = _db.Products.Count(p => p.StockItemId == s.Id)
        });

    public async Task<StockPageViewModel> GetPageAsync(CancellationToken ct = default)
    {
        var items = await Dtos().ToListAsync(ct);
        await FillSplitAsync(items, ct);
        var others = await _db.Products.AsNoTracking()
            .Where(p => p.StockItemId == null)
            .OrderBy(p => p.Category.Name).ThenBy(p => p.Name)
            .Select(p => new ManolyWarehouse.Application.ViewModels.StockLookupRow
            {
                ProductId = p.Id,
                ProductName = p.Name,
                CategoryName = p.Category.Name,
                TotalBundles =
                    (p.ShelfInventories.Sum(si => (int?)si.BundleCount) ?? 0) +
                    (p.AreaZInventories.Where(az => !az.IsDispatched).Sum(az => (int?)az.BundleCount) ?? 0),
                ShelfBundles = p.ShelfInventories.Sum(si => (int?)si.BundleCount) ?? 0,
                AlertAt = p.AlertAt,
            })
            .ToListAsync(ct);

        // Area Z per warehouse for the other products (the rest is on the shelves)
        var otherIds = others.Select(o => o.ProductId).ToList();
        var otherZ = await _db.AreaZInventory.AsNoTracking()
            .Where(a => !a.IsDispatched && otherIds.Contains(a.ProductId))
            .GroupBy(a => new { a.ProductId, a.Warehouse.Name })
            .Select(g => new { g.Key.ProductId, g.Key.Name, Qty = g.Sum(a => a.BundleCount) })
            .ToListAsync(ct);
        foreach (var o in others)
            o.AreaZ = otherZ.Where(z => z.ProductId == o.ProductId).Select(z => new WhereQty(z.Name, z.Qty)).ToList();

        return new StockPageViewModel { Items = items, OtherProducts = others };
    }

    /// <summary>
    /// Split every stock line into the warehouse and Area Z (per Area Z warehouse), in the line's unit.
    /// Area Z comes from the linked products in Area Z; the warehouse is the rest
    /// (the warehouse column for Metro/SH, otherwise the total), since Area Z moves are already in it.
    /// </summary>
    private async Task FillSplitAsync(List<StockItemDto> items, CancellationToken ct)
    {
        var z = await _db.AreaZInventory.AsNoTracking()
            .Where(a => !a.IsDispatched && a.Product.StockItemId != null)
            .Select(a => new { Sid = a.Product.StockItemId!.Value, a.BundleCount, a.UnitsPerBundle, W = a.Warehouse.Name, WOrder = a.Warehouse.SortOrder })
            .ToListAsync(ct);
        var whCol = await _db.StockItems.AsNoTracking().Select(s => new { s.Id, s.Warehouse }).ToDictionaryAsync(s => s.Id, s => s.Warehouse, ct);

        foreach (var i in items)
        {
            if (i.QtyText is not null) continue;            // codes written as "2×20": no split
            var cartons = StockItem.CountsInCartons(i.Family);
            i.AreaZ = z.Where(a => a.Sid == i.Id)
                .GroupBy(a => new { a.W, a.WOrder }).OrderBy(g => g.Key.WOrder)
                .Select(g => new WhereQty(g.Key.W, g.Sum(a => cartons ? a.BundleCount : a.BundleCount * a.UnitsPerBundle)))
                .ToList();
            var baseQty = whCol.GetValueOrDefault(i.Id) ?? i.Total;
            if (baseQty is null && i.AreaZ.Count == 0) continue;   // no numbers at all yet
            i.Shelves = (baseQty ?? 0) - i.AreaZ.Sum(a => a.Qty);
        }
    }

    public async Task<StockItemDetailViewModel?> GetItemAsync(int id, CancellationToken ct = default)
    {
        var item = await _db.StockItems.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (item is null) return null;
        var linked = await _db.Products.AsNoTracking().Where(p => p.StockItemId == id)
            .OrderBy(p => p.Name).Select(p => new { p.Id, p.Name }).ToListAsync(ct);
        var moves = await _db.StockMovements.AsNoTracking().Where(m => m.StockItemId == id)
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(100).ToListAsync(ct);
        var cartons = StockItem.CountsInCartons(item.Family);
        var shelves = (await _db.ShelfInventory.AsNoTracking()
                .Where(si => si.Product.StockItemId == id)
                .Select(si => new { si.Shelf.Code, si.Position, si.BundleCount, si.UnitsPerBundle })
                .ToListAsync(ct))
            .OrderBy(s => s.Code).ThenBy(s => s.Position)
            .Select(s => new WhereQty($"{s.Code} · {s.Position}", cartons ? s.BundleCount : s.BundleCount * s.UnitsPerBundle))
            .ToList();
        var areaZ = (await _db.AreaZInventory.AsNoTracking()
                .Where(a => !a.IsDispatched && a.Product.StockItemId == id)
                .Select(a => new { a.Warehouse.Name, a.Warehouse.SortOrder, a.BundleCount, a.UnitsPerBundle })
                .ToListAsync(ct))
            .GroupBy(a => new { a.Name, a.SortOrder }).OrderBy(g => g.Key.SortOrder)
            .Select(g => new WhereQty(g.Key.Name, g.Sum(a => cartons ? a.BundleCount : a.BundleCount * a.UnitsPerBundle)))
            .ToList();

        return new StockItemDetailViewModel
        {
            Shelves = shelves,
            AreaZ = areaZ,
            Item = item,
            LinkedProducts = linked.Select(p => (p.Id, p.Name)).ToList(),
            Movements = moves
        };
    }

    public async Task UpdateAsync(int id, int? warehouse, int? shops, int? ordered, int? onWay, int? total,
        string? note, CancellationToken ct = default)
    {
        var userId = _currentUser.UserId ?? throw new InvalidOperationException("No authenticated user in context.");
        var item = await _db.StockItems.FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new DomainException("صنف المخزون غير موجود.");

        // The warehouse and total numbers come only from the shelves + Area Z; محلات is gone.
        warehouse = item.Warehouse; total = item.Total; shops = null;

        if (item.Warehouse == warehouse && item.Shops == shops && item.Ordered == ordered
            && item.OnWay == onWay && item.Total == total)
            return;

        var before = item.Total;
        item.SetValues(warehouse, shops, ordered, onWay, total, userId);
        var reason = "تعديل يدوي" + (string.IsNullOrWhiteSpace(note) ? "" : $" — {note.Trim()}");
        _db.StockMovements.Add(StockMovement.Create(item, total.HasValue && before.HasValue ? total - before : null,
            before, total, reason.Length > 300 ? reason[..300] : reason, userId, _currentUser.UserName));
        await _db.SaveChangesAsync(ct);

        await _activityLog.RecordAsync(ActivityArea.Stock,
            $"عدّل مخزون «{item.DisplayName}» — المجموع من {before?.ToString() ?? "—"} إلى {total?.ToString() ?? "—"}", ct);
    }

    public async Task<IReadOnlyList<StockItemDto>> ListForLinkingAsync(CancellationToken ct = default)
        => await Dtos().Where(d => d.Family != "metro-code").ToListAsync(ct);

    public async Task<StockItemDto?> GetLinkForProductAsync(int productId, CancellationToken ct = default)
    {
        var id = await _db.Products.AsNoTracking().Where(p => p.Id == productId).Select(p => p.StockItemId).FirstOrDefaultAsync(ct);
        return id is null ? null : await Dtos().FirstOrDefaultAsync(d => d.Id == id, ct);
    }

    public async Task LinkProductAsync(int productId, int? stockItemId, CancellationToken ct = default)
    {
        var userId = _currentUser.UserId ?? throw new InvalidOperationException("No authenticated user in context.");
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == productId, ct)
            ?? throw new DomainException("المنتج غير موجود.");
        if (product.StockItemId == stockItemId) return;

        StockItem? item = null;
        if (stockItemId is not null)
            item = await _db.StockItems.FirstOrDefaultAsync(s => s.Id == stockItemId, ct)
                ?? throw new DomainException("صنف المخزون غير موجود.");

        product.LinkStock(stockItemId, userId);
        await _db.SaveChangesAsync(ct);
        await _activityLog.RecordAsync(ActivityArea.Stock, item is null
            ? $"ألغى ربط «{product.Name}» بالمخزون"
            : $"ربط «{product.Name}» بمخزون «{item.DisplayName}»", ct);
    }

    // ─── Excel download for preparing orders ───────────────────────────
    public async Task<byte[]> ExportExcelAsync(CancellationToken ct = default)
    {
        var items = await _db.StockItems.AsNoTracking().OrderBy(s => s.SortOrder).ToListAsync(ct);
        using var wb = new XLWorkbook();
        wb.RightToLeft = true;

        void Drawers(string family, string sheet)
        {
            var ws = wb.Worksheets.Add(sheet);
            ws.RightToLeft = true;
            var h = new[] { "الصنف", "اللون", "المخزن", "للطلب", "بالطريق", "مجموع" };
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];
            int r = 2;
            foreach (var s in items.Where(i => i.Family == family))
            {
                ws.Cell(r, 1).Value = s.Name;
                ws.Cell(r, 2).Value = s.ColorLabel;
                Set(ws.Cell(r, 3), s.Warehouse); Set(ws.Cell(r, 4), s.Ordered);
                Set(ws.Cell(r, 5), s.OnWay); Set(ws.Cell(r, 6), s.Total);
                r++;
            }
            Style(ws);
        }

        Drawers("metro", "جرار ميترو");
        Drawers("sh", "جرار SH");

        {
            var ws = wb.Worksheets.Add("ميترو أكواد وتندم");
            ws.RightToLeft = true;
            ws.Cell(1, 1).Value = "الصنف"; ws.Cell(1, 2).Value = "اللون"; ws.Cell(1, 3).Value = "الكمية";
            int r = 2;
            foreach (var s in items.Where(i => i.Family is "metro-code" or "metro-tandem"))
            {
                ws.Cell(r, 1).Value = s.Name; ws.Cell(r, 2).Value = s.ColorLabel;
                if (s.QtyText is not null) ws.Cell(r, 3).Value = s.QtyText; else Set(ws.Cell(r, 3), s.Total);
                r++;
            }
            Style(ws);
        }

        {
            var ws = wb.Worksheets.Add("براغي اتيكو");
            ws.RightToLeft = true;
            var h = new[] { "الصنف", "العدد", "Carton", "Box", "ordering" };
            for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];
            int r = 2;
            foreach (var s in items.Where(i => i.Family == "screws"))
            {
                var x = Extra(s);
                ws.Cell(r, 1).Value = s.Name; Set(ws.Cell(r, 2), s.Total);
                ws.Cell(r, 3).Value = x.GetValueOrDefault("Carton")?.ToString() ?? "";
                ws.Cell(r, 4).Value = x.GetValueOrDefault("Box")?.ToString() ?? "";
                ws.Cell(r, 5).Value = x.GetValueOrDefault("ordering")?.ToString() ?? "";
                r++;
            }
            Style(ws);
        }

        {
            var ws = wb.Worksheets.Add("الكنت");
            ws.RightToLeft = true;
            var kent = items.Where(i => i.Family == "kent").ToList();
            var orderCols = kent.SelectMany(k => Extra(k).Keys).Distinct().ToList();
            ws.Cell(1, 1).Value = "الاسم"; ws.Cell(1, 2).Value = "العدد";
            for (int c = 0; c < orderCols.Count; c++) ws.Cell(1, c + 3).Value = orderCols[c];
            int r = 2;
            foreach (var k in kent)
            {
                var x = Extra(k);
                ws.Cell(r, 1).Value = k.Name; Set(ws.Cell(r, 2), k.Total);
                for (int c = 0; c < orderCols.Count; c++)
                    if (x.TryGetValue(orderCols[c], out var v) && v is not null) ws.Cell(r, c + 3).Value = v.ToString();
                r++;
            }
            Style(ws);
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();

        static void Set(IXLCell cell, int? v) { if (v.HasValue) cell.Value = v.Value; }
        static void Style(IXLWorksheet ws)
        {
            var head = ws.Row(1);
            head.Style.Font.Bold = true;
            head.Style.Fill.BackgroundColor = XLColor.FromHtml("#CA292E");
            head.Style.Font.FontColor = XLColor.White;
            ws.SheetView.FreezeRows(1);
            ws.Columns().AdjustToContents();
        }
    }

    private static Dictionary<string, object?> Extra(StockItem s)
    {
        if (string.IsNullOrEmpty(s.ExtraJson)) return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(s.ExtraJson)!
                .ToDictionary(kv => kv.Key, kv => (object?)(kv.Value.ValueKind switch
                {
                    JsonValueKind.Number => kv.Value.GetDouble(),
                    JsonValueKind.String => kv.Value.GetString(),
                    _ => null
                }));
        }
        catch (JsonException) { return new(); }
    }

    // ─── Match with the warehouse ───────────────────────────────────────
    public static readonly string[] WarehouseFamilies = { "metro", "sh", "screws", "kent" };

    /// <summary>
    /// 1. Links every unlinked product (shelves, Area Z, catalog) to its Metro/SH/screws/Kent line by name.
    /// 2. Sets every line that has linked products to exactly shelves + Area Z (pieces for drawers,
    ///    cartons for screws/Kent). Lines with no linked product are left as they are.
    /// The previous number stays in each line's history.
    /// </summary>
    public static async Task<(int Linked, int Changed)> MatchWithWarehouseAsync(
        AppDbContext db, string? userId, string? userName, CancellationToken ct = default)
    {
        // Every line follows the warehouse: shelves + Area Z of its products. A line with no product is 0.
        var lines = await db.StockItems.Where(s => s.QtyText == null).OrderBy(s => s.SortOrder).ToListAsync(ct);
        var matchable = lines.Where(s => WarehouseFamilies.Contains(s.Family)).ToList();

        var linked = 0;
        foreach (var p in await db.Products.Where(p => p.StockItemId == null).ToListAsync(ct))
        {
            var line = StockMatcher.Match(p.Name, matchable);
            if (line is null) continue;
            p.LinkStock(line.Id, userId ?? "import");
            linked++;
        }
        await db.SaveChangesAsync(ct);

        var ids = lines.Select(l => l.Id).ToList();
        var shelf = await db.ShelfInventory.AsNoTracking()
            .Where(si => si.Product.StockItemId != null && ids.Contains(si.Product.StockItemId!.Value))
            .Select(si => new { Sid = si.Product.StockItemId!.Value, si.BundleCount, si.UnitsPerBundle }).ToListAsync(ct);
        var z = await db.AreaZInventory.AsNoTracking()
            .Where(a => !a.IsDispatched && a.Product.StockItemId != null && ids.Contains(a.Product.StockItemId!.Value))
            .Select(a => new { Sid = a.Product.StockItemId!.Value, a.BundleCount, a.UnitsPerBundle }).ToListAsync(ct);
        var hasLink = (await db.Products.Where(p => p.StockItemId != null && ids.Contains(p.StockItemId!.Value))
            .Select(p => p.StockItemId!.Value).Distinct().ToListAsync(ct)).ToHashSet();

        var changed = 0;
        foreach (var line in lines)
        {
            var cartons = StockItem.CountsInCartons(line.Family);
            var qty = shelf.Where(s => s.Sid == line.Id).Sum(s => cartons ? s.BundleCount : s.BundleCount * s.UnitsPerBundle)
                    + z.Where(a => a.Sid == line.Id).Sum(a => cartons ? a.BundleCount : a.BundleCount * a.UnitsPerBundle);
            var drawer = line.Family is "metro" or "sh";
            if (line.Total == qty && (!drawer || line.Warehouse == qty)) continue;
            var before = line.Total;
            line.SetValues(drawer ? qty : line.Warehouse, line.Shops, line.Ordered, line.OnWay, qty, userId ?? "import");
            db.StockMovements.Add(StockMovement.Create(line, qty - (before ?? 0), before, qty,
                hasLink.Contains(line.Id) ? "مطابقة مع المستودع (الرفوف + Area Z)" : "غير موجود في المستودع ولا في Area Z — المجموع 0",
                userId, userName ?? "مطابقة"));
            changed++;
        }
        await db.SaveChangesAsync(ct);
        return (linked, changed);
    }

    public async Task<string> ConnectProductAsync(int productId, string target, CancellationToken ct = default)
    {
        var userId = _currentUser.UserId ?? throw new InvalidOperationException("No authenticated user in context.");
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == productId, ct)
            ?? throw new DomainException("المنتج غير موجود.");

        StockItem line;
        if (target.StartsWith("line:") && int.TryParse(target[5..], out var lineId))
        {
            line = await _db.StockItems.FirstOrDefaultAsync(s => s.Id == lineId, ct)
                ?? throw new DomainException("صنف المخزون غير موجود.");
        }
        else if (target.StartsWith("new:") && NewLineFamilies.Contains(target[4..]))
        {
            var family = target[4..];
            var sort = (await _db.StockItems.MaxAsync(s => (int?)s.SortOrder, ct) ?? 0) + 1;
            line = StockItem.Create(family, product.Name.Trim(), null, StockGroupRegistry.IsCustom(family) ? null : "أخرى", null, null, sort,
                null, family is "metro" or "sh" ? 0 : null, null, null, null, 0, null, null);
            _db.StockItems.Add(line);
            await _db.SaveChangesAsync(ct);
        }
        else throw new DomainException("اختر صنفاً من القائمة.");

        product.LinkStock(line.Id, userId);
        await _db.SaveChangesAsync(ct);

        // The line now follows the warehouse: set it to everything its products have on shelves + Area Z
        var cartons = StockItem.CountsInCartons(line.Family);
        var shelf = await _db.ShelfInventory.Where(si => si.Product.StockItemId == line.Id)
            .Select(si => new { si.BundleCount, si.UnitsPerBundle }).ToListAsync(ct);
        var z = await _db.AreaZInventory.Where(a => !a.IsDispatched && a.Product.StockItemId == line.Id)
            .Select(a => new { a.BundleCount, a.UnitsPerBundle }).ToListAsync(ct);
        var qty = shelf.Sum(s => cartons ? s.BundleCount : s.BundleCount * s.UnitsPerBundle)
                + z.Sum(a => cartons ? a.BundleCount : a.BundleCount * a.UnitsPerBundle);
        var before = line.Total;
        if (before != qty || (line.Family is "metro" or "sh" && line.Warehouse != qty))
        {
            line.SetValues(line.Family is "metro" or "sh" ? qty : line.Warehouse, line.Shops, line.Ordered, line.OnWay, qty, userId);
            _db.StockMovements.Add(StockMovement.Create(line, qty - (before ?? 0), before, qty,
                $"ربط «{product.Name}» — مطابقة مع المستودع", userId, _currentUser.UserName));
            await _db.SaveChangesAsync(ct);
        }
        await _activityLog.RecordAsync(ActivityArea.Stock, $"ربط «{product.Name}» بمخزون «{line.DisplayName}»", ct);
        return line.DisplayName;
    }

    public async Task<ConnectViewModel?> GetConnectAsync(int productId, CancellationToken ct = default)
    {
        var p = await _db.Products.AsNoTracking().Where(x => x.Id == productId)
            .Select(x => new
            {
                x.Id, x.Name, x.StockItemId,
                Shelves = x.ShelfInventories.Select(si => si.Shelf.Code).ToList(),
                InZ = x.AreaZInventories.Any(a => !a.IsDispatched)
            }).FirstOrDefaultAsync(ct);
        if (p is null) return null;
        var lines = await _db.StockItems.AsNoTracking().Where(s => s.QtyText == null && s.Family != "metro-tandem")
            .OrderBy(s => s.SortOrder).ToListAsync(ct);
        var suggested = StockMatcher.Match(p.Name, lines);
        return new ConnectViewModel
        {
            ProductId = p.Id, ProductName = p.Name, CurrentId = p.StockItemId, SuggestedId = suggested?.Id,
            GuessFamily = suggested?.Family ?? GuessFamily(p.Name),
            Where = string.Join(" ", p.Shelves.Distinct().OrderBy(x => x)) + (p.InZ ? " Area Z" : ""),
            Lines = lines.Select(l => new StockItemDto { Id = l.Id, Family = l.Family, Name = l.Name, Color = l.Color, Total = l.Total }).ToList()
        };
    }

    public async Task<LinkCandidatesViewModel?> GetLinkCandidatesAsync(int stockItemId, CancellationToken ct = default)
    {
        var item = await _db.StockItems.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stockItemId, ct);
        if (item is null) return null;
        var rows = await _db.Products.AsNoTracking()
            .Where(p => p.StockItemId != stockItemId && (p.ShelfInventories.Any() || p.AreaZInventories.Any(a => !a.IsDispatched)))
            .Select(p => new
            {
                p.Id, p.Name,
                Shelves = p.ShelfInventories.Select(si => si.Shelf.Code).ToList(),
                InZ = p.AreaZInventories.Any(a => !a.IsDispatched),
                LinkedTo = p.StockItem == null ? null : p.StockItem.Name
            }).ToListAsync(ct);
        var fam = item.Family;
        return new LinkCandidatesViewModel
        {
            Item = item,
            Products = rows
                .OrderBy(r => r.LinkedTo != null)                       // not connected first
                .ThenBy(r => GuessFamily(r.Name) == fam ? 0 : 1)         // same family next
                .ThenBy(r => r.Name)
                .Select(r => (r.Id, r.Name, string.Join(" ", r.Shelves.Distinct().OrderBy(x => x)) + (r.InZ ? " Area Z" : ""), r.LinkedTo))
                .ToList()
        };
    }

    // ─── Alerts: finished / about to finish ────────────────────────────
    /// <summary>
    /// Stock lines (Metro, SH, screws, Kent, Smirdex, new lines) by their total, and other products by
    /// shelves + Area Z bundles. A row is listed when it is finished (≤ 0) or at/below its own warning number.
    /// AlertAt -1 = never warn. Other products only warn when they have a warning number or a
    /// shelf/Area Z row that reached 0 — never-stocked catalog items stay quiet.
    /// </summary>
    public async Task<IReadOnlyList<AlertRow>> GetAlertsAsync(CancellationToken ct = default)
    {
        var lines = await _db.StockItems.AsNoTracking()
            .Where(s => s.Total != null && s.QtyText == null && (s.AlertAt == null || s.AlertAt >= 0))
            .Where(s => s.Total <= (s.AlertAt ?? 0))
            .Where(s => _db.Products.Any(p => p.StockItemId == s.Id))   // not in the warehouse = not in the stock
            .OrderBy(s => s.SortOrder)
            .Select(s => new { s.Id, s.Family, s.Name, s.Color, s.Total, s.AlertAt })
            .ToListAsync(ct);
        var rows = lines.Select(s => new AlertRow(true, s.Id, FamilyNames.GetValueOrDefault(s.Family, s.Family),
            s.Name + (s.Color == "white" ? " — أبيض" : s.Color == "grey" ? " — سكني" : ""),
            s.Total!.Value, s.AlertAt, StockItem.CountsInCartons(s.Family) ? "كرتونة" : "حبة")).ToList();

        var products = await _db.Products.AsNoTracking()
            .Where(p => p.StockItemId == null && (p.AlertAt == null || p.AlertAt >= 0))
            .Select(p => new
            {
                p.Id, p.Name, Cat = p.Category.Name, p.AlertAt,
                Qty = (p.ShelfInventories.Sum(si => (int?)si.BundleCount) ?? 0)
                    + (p.AreaZInventories.Where(a => !a.IsDispatched).Sum(a => (int?)a.BundleCount) ?? 0),
                HasRows = p.ShelfInventories.Any() || p.AreaZInventories.Any(a => !a.IsDispatched)
            })
            .Where(p => (p.AlertAt != null && p.Qty <= p.AlertAt) || (p.AlertAt == null && p.HasRows && p.Qty <= 0))
            .OrderBy(p => p.Cat).ThenBy(p => p.Name)
            .ToListAsync(ct);
        rows.AddRange(products.Select(p => new AlertRow(false, p.Id, p.Cat, p.Name, p.Qty, p.AlertAt, "ربطة")));

        // Area Z warnings: products whose Area Z bundles reached their Area Z number
        var z = await _db.Products.AsNoTracking()
            .Where(p => p.AreaZAlertAt != null)
            .Select(p => new
            {
                p.Id, p.Name, p.AreaZAlertAt,
                Qty = p.AreaZInventories.Where(a => !a.IsDispatched).Sum(a => (int?)a.BundleCount) ?? 0,
                Wh = p.AreaZInventories.OrderByDescending(a => a.CreatedAt).Select(a => a.Warehouse.Name).FirstOrDefault()
            })
            .Where(p => p.Qty <= p.AreaZAlertAt)
            .OrderBy(p => p.Name)
            .ToListAsync(ct);
        rows.AddRange(z.Select(p => new AlertRow(false, p.Id, "Area Z" + (p.Wh == null ? "" : " · " + p.Wh), p.Name, p.Qty, p.AreaZAlertAt, "ربطة", AreaZ: true)));

        // The wood warehouse has its own warnings page (/wood/alerts), kept apart from these
        return rows;
    }

    public async Task<IReadOnlyList<AlertRow>> GetAlertSettingsAsync(CancellationToken ct = default)
    {
        var lines = await _db.StockItems.AsNoTracking()
            .Where(s => s.Total != null && s.QtyText == null)
            .Where(s => _db.Products.Any(p => p.StockItemId == s.Id))
            .OrderBy(s => s.SortOrder)
            .Select(s => new { s.Id, s.Family, s.Name, s.Color, s.Total, s.AlertAt })
            .ToListAsync(ct);
        var rows = lines.Select(s => new AlertRow(true, s.Id, FamilyNames.GetValueOrDefault(s.Family, s.Family),
            s.Name + (s.Color == "white" ? " — أبيض" : s.Color == "grey" ? " — سكني" : ""),
            s.Total!.Value, s.AlertAt, StockItem.CountsInCartons(s.Family) ? "كرتونة" : "حبة")).ToList();

        var products = await _db.Products.AsNoTracking()
            .Where(p => p.StockItemId == null && (p.AlertAt != null || p.ShelfInventories.Any() || p.AreaZInventories.Any(a => !a.IsDispatched)))
            .Select(p => new
            {
                p.Id, p.Name, Cat = p.Category.Name, p.AlertAt,
                Qty = (p.ShelfInventories.Sum(si => (int?)si.BundleCount) ?? 0)
                    + (p.AreaZInventories.Where(a => !a.IsDispatched).Sum(a => (int?)a.BundleCount) ?? 0)
            })
            .OrderBy(p => p.Cat).ThenBy(p => p.Name)
            .ToListAsync(ct);
        rows.AddRange(products.Select(p => new AlertRow(false, p.Id, p.Cat, p.Name, p.Qty, p.AlertAt, "ربطة")));

        var z = await _db.Products.AsNoTracking()
            .Where(p => p.AreaZAlertAt != null || p.AreaZInventories.Any(a => !a.IsDispatched))
            .Select(p => new
            {
                p.Id, p.Name, p.AreaZAlertAt,
                Qty = p.AreaZInventories.Where(a => !a.IsDispatched).Sum(a => (int?)a.BundleCount) ?? 0,
                Wh = p.AreaZInventories.OrderByDescending(a => a.CreatedAt).Select(a => a.Warehouse.Name).FirstOrDefault()
            })
            .OrderBy(p => p.Wh).ThenBy(p => p.Name)
            .ToListAsync(ct);
        rows.AddRange(z.Select(p => new AlertRow(false, p.Id, p.Wh ?? "Area Z", p.Name, p.Qty, p.AreaZAlertAt, "ربطة", AreaZ: true)));
        return rows;
    }

    public async Task SetAreaZAlertAsync(int productId, int? at, CancellationToken ct = default)
    {
        var p = await _db.Products.FirstOrDefaultAsync(x => x.Id == productId, ct) ?? throw new DomainException("المنتج غير موجود.");
        p.SetAreaZAlertAt(at);
        await _db.SaveChangesAsync(ct);
        await _activityLog.RecordAsync(ActivityArea.Stock, at is null ? $"تنبيه Area Z «{p.Name}»: متوقف"
            : at == 0 ? $"تنبيه Area Z «{p.Name}»: عند النفاد" : $"تنبيه Area Z «{p.Name}»: عند {at} ربطة أو أقل", ct);
    }

    /// <summary>Turns the Area Z warning on (or off) for every product now in one Area Z warehouse.</summary>
    public async Task<int> SetAreaZAlertForWarehouseAsync(int warehouseId, int? at, CancellationToken ct = default)
    {
        var products = await _db.Products.Where(p => p.AreaZInventories.Any(a => !a.IsDispatched && a.WarehouseId == warehouseId)).ToListAsync(ct);
        foreach (var p in products) p.SetAreaZAlertAt(at);
        await _db.SaveChangesAsync(ct);
        var wh = await _db.AreaZWarehouses.Where(w => w.Id == warehouseId).Select(w => w.Name).FirstOrDefaultAsync(ct);
        await _activityLog.RecordAsync(ActivityArea.Stock, at is null ? $"أوقف تنبيه Area Z لكل منتجات {wh} ({products.Count})"
            : $"شغّل تنبيه Area Z عند النفاد لكل منتجات {wh} ({products.Count})", ct);
        return products.Count;
    }

    public async Task<int?> GetProductAlertAtAsync(int productId, CancellationToken ct = default)
        => await _db.Products.AsNoTracking().Where(p => p.Id == productId).Select(p => p.AlertAt).FirstOrDefaultAsync(ct);

    public async Task<int> CountAlertsAsync(CancellationToken ct = default) => (await GetAlertsAsync(ct)).Count;

    public async Task SetAlertAsync(bool isLine, int id, int? alertAt, CancellationToken ct = default)
    {
        var userId = _currentUser.UserId ?? throw new InvalidOperationException("No authenticated user in context.");
        string name;
        if (isLine)
        {
            var s = await _db.StockItems.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException("صنف المخزون غير موجود.");
            s.SetAlertAt(alertAt); name = s.DisplayName;
        }
        else
        {
            var p = await _db.Products.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException("المنتج غير موجود.");
            p.SetAlertAt(alertAt); name = p.Name;
        }
        await _db.SaveChangesAsync(ct);
        await _activityLog.RecordAsync(ActivityArea.Stock, alertAt switch
        {
            null => $"تنبيه «{name}»: عند النفاد فقط",
            < 0 => $"تنبيه «{name}»: بدون تنبيه",
            _ => $"تنبيه «{name}»: عند {alertAt} أو أقل"
        }, ct);
    }

    public static string? GuessFamily(string n)
    {
        var x = n.ToLowerInvariant();
        if (x.Contains("كنت")) return "kent";
        if (x.Contains("براغي") || x.Contains("برغي")) return "screws";
        if (x.Contains("حف") || x.Contains("سفنج")) return "smirdex";
        if (x.Contains("ميترو") || x.Contains("metro")) return "metro";
        if (System.Text.RegularExpressions.Regex.IsMatch(x, @"\bsh\b")) return "sh";
        return null;
    }

    public async Task<(int Linked, int Changed)> MatchNowAsync(CancellationToken ct = default)
    {
        var userId = _currentUser.UserId ?? throw new InvalidOperationException("No authenticated user in context.");
        var r = await MatchWithWarehouseAsync(_db, userId, _currentUser.UserName, ct);
        await _activityLog.RecordAsync(ActivityArea.Stock,
            $"طابق المخزون مع المستودع — ربط {r.Linked} منتج، تعديل {r.Changed} صنف", ct);
        return r;
    }

    /// <summary>What still doesn't match: lines with no product in the warehouse, and products that look like
    /// Metro/SH/screws/Kent but couldn't be matched to a line.</summary>
    public async Task<StockCheckViewModel> GetCheckAsync(CancellationToken ct = default)
    {
        var lines = await _db.StockItems.AsNoTracking().Where(s => WarehouseFamilies.Contains(s.Family)).OrderBy(s => s.SortOrder).ToListAsync(ct);
        var linkedIds = (await _db.Products.Where(p => p.StockItemId != null).Select(p => p.StockItemId!.Value).Distinct().ToListAsync(ct)).ToHashSet();
        var noProduct = lines.Where(l => !linkedIds.Contains(l.Id) && l.QtyText == null)
            .Select(l => new StockItemDto { Id = l.Id, Family = l.Family, Name = l.Name, Color = l.Color, Total = l.Total }).ToList();

        var look = new System.Text.RegularExpressions.Regex(@"ميترو|metro|\bsh\b|كنت|براغي|اتيكو", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var candidates = await _db.Products.AsNoTracking().Where(p => p.StockItemId == null)
            .Select(p => new
            {
                p.Id, p.Name,
                Shelves = p.ShelfInventories.Select(si => si.Shelf.Code).ToList(),
                InZ = p.AreaZInventories.Any(a => !a.IsDispatched)
            }).ToListAsync(ct);
        var proper = lines.Where(l => l.DrawerType != "أخرى").ToList();
        var unmatched = candidates.Where(c => look.IsMatch(c.Name) && (c.Shelves.Count > 0 || c.InZ))
            .Select(c => (c.Id, c.Name, Where: string.Join(" ", c.Shelves.Distinct().OrderBy(x => x)) + (c.InZ ? " Area Z" : ""),
                          SuggestedId: StockMatcher.Match(c.Name, proper)?.Id))
            .OrderBy(c => c.Name).ToList();
        var all = lines.Concat(await _db.StockItems.AsNoTracking().Where(s => s.Family == "smirdex").OrderBy(s => s.SortOrder).ToListAsync(ct))
            .Where(l => l.QtyText == null)
            .Select(l => new StockItemDto { Id = l.Id, Family = l.Family, Name = l.Name, Color = l.Color, Total = l.Total }).ToList();
        return new StockCheckViewModel { LinesWithoutProduct = noProduct, UnmatchedProducts = unmatched, AllLines = all };
    }
}

public class StockCheckViewModel
{
    public IReadOnlyList<StockItemDto> LinesWithoutProduct { get; init; } = Array.Empty<StockItemDto>();
    public IReadOnlyList<(int Id, string Name, string Where, int? SuggestedId)> UnmatchedProducts { get; init; } = Array.Empty<(int, string, string, int?)>();
    public IReadOnlyList<StockItemDto> AllLines { get; init; } = Array.Empty<StockItemDto>();
}
