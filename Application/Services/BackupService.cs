using System.IO.Compression;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using ManolyWarehouse.Domain.Entities;
using ManolyWarehouse.Extensions;
using ManolyWarehouse.Infrastructure.Persistence;

namespace ManolyWarehouse.Application.Services;

public record BackupInfo(int Id, DateTime CreatedAt, string Kind, string FileName, int SizeBytes, string? CreatedBy);

public interface IBackupService
{
    /// <summary>Makes a backup of everything and keeps it in the app (the last 30 are kept).</summary>
    Task<BackupFile> CreateAsync(string kind, string? createdBy, CancellationToken ct = default);
    Task<IReadOnlyList<BackupInfo>> ListAsync(CancellationToken ct = default);
    Task<BackupFile?> GetAsync(int id, CancellationToken ct = default);
}

/// <summary>
/// A backup is one .zip: «النسخة الاحتياطية.xlsx» (one sheet per part, easy to read) and «data.json»
/// (every row, for putting the data back if ever needed). Passwords are never included.
/// </summary>
public class BackupService : IBackupService
{
    public const int Keep = 30;
    private readonly AppDbContext _db;
    public BackupService(AppDbContext db) => _db = db;

    public async Task<BackupFile> CreateAsync(string kind, string? createdBy, CancellationToken ct = default)
    {
        var bytes = await BuildAsync(ct);
        var stamp = DateTime.UtcNow.ToLocal().ToString("yyyy-MM-dd HH.mm");
        var file = BackupFile.Create(kind, $"Manoly backup {stamp}.zip", bytes, createdBy);
        _db.BackupFiles.Add(file);
        await _db.SaveChangesAsync(ct);

        // Keep the newest 30
        var old = await _db.BackupFiles.OrderByDescending(b => b.CreatedAt).Skip(Keep).ToListAsync(ct);
        if (old.Count > 0) { _db.BackupFiles.RemoveRange(old); await _db.SaveChangesAsync(ct); }
        return file;
    }

    public async Task<IReadOnlyList<BackupInfo>> ListAsync(CancellationToken ct = default) =>
        await _db.BackupFiles.AsNoTracking().OrderByDescending(b => b.CreatedAt)
            .Select(b => new BackupInfo(b.Id, b.CreatedAt, b.Kind, b.FileName, b.SizeBytes, b.CreatedBy)).ToListAsync(ct);

    public Task<BackupFile?> GetAsync(int id, CancellationToken ct = default) =>
        _db.BackupFiles.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);

    private async Task<byte[]> BuildAsync(CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-30);
        var groups = StockService.FamilyNames;

        var lines = await _db.StockItems.AsNoTracking().OrderBy(s => s.SortOrder).ToListAsync(ct);
        var shelves = await _db.ShelfInventory.AsNoTracking()
            .Select(si => new { si.Id, Shelf = si.Shelf.Code, si.Position, si.ProductId, Product = si.Product.Name, si.BundleCount, si.UnitsPerBundle })
            .OrderBy(x => x.Shelf).ThenBy(x => x.Position).ToListAsync(ct);
        var areaZ = await _db.AreaZInventory.AsNoTracking().Where(a => !a.IsDispatched)
            .Select(a => new { a.Id, Warehouse = a.Warehouse.Name, a.ProductId, Product = a.Product.Name, a.BundleCount, a.UnitsPerBundle, a.Notes, a.CreatedAt })
            .OrderBy(x => x.Warehouse).ThenBy(x => x.Product).ToListAsync(ct);
        var products = await _db.Products.AsNoTracking()
            .Select(p => new { p.Id, p.Name, Category = p.Category.Name, p.StockItemId, p.AlertAt, p.AreaZAlertAt })
            .OrderBy(x => x.Category).ThenBy(x => x.Name).ToListAsync(ct);
        var wood = await _db.WoodItems.AsNoTracking().OrderBy(w => w.SortOrder).ThenBy(w => w.Type).ToListAsync(ct);
        var users = await _db.Users.AsNoTracking()
            .Select(u => new { u.UserName, u.FullName, u.IsAdmin, u.IsActive, u.EditScope }).OrderBy(u => u.UserName).ToListAsync(ct);
        var stockMoves = await _db.StockMovements.AsNoTracking().Where(m => m.CreatedAt >= since)
            .Select(m => new { m.CreatedAt, Line = m.StockItem.Name, m.TotalBefore, m.TotalAfter, m.Reason, m.UserName })
            .OrderByDescending(m => m.CreatedAt).ToListAsync(ct);
        var woodMoves = await (from m in _db.WoodMovements.AsNoTracking()
                               join w in _db.WoodItems.AsNoTracking() on m.WoodItemId equals w.Id
                               where m.CreatedAt >= since
                               orderby m.CreatedAt descending
                               select new { m.CreatedAt, Item = w.Name ?? w.Type, m.Before, m.After, m.Reason, m.UserName }).ToListAsync(ct);
        var activity = await _db.ActivityLogs.AsNoTracking().Where(a => a.CreatedAt >= since)
            .OrderByDescending(a => a.CreatedAt).Select(a => new { a.CreatedAt, Area = a.Area.ToString(), a.Action, a.PerformedByName }).ToListAsync(ct);
        var stockGroups = await _db.StockGroups.AsNoTracking().ToListAsync(ct);
        var zWarehouses = await _db.AreaZWarehouses.AsNoTracking().ToListAsync(ct);
        var categories = await _db.Categories.AsNoTracking().Select(c => new { c.Id, c.Name }).ToListAsync(ct);

        // ── The Excel file ──
        using var wb = new XLWorkbook();
        void Sheet(string name, string[] head, IEnumerable<object?[]> rows)
        {
            var ws = wb.AddWorksheet(name);
            ws.RightToLeft = true;
            for (var c = 0; c < head.Length; c++) ws.Cell(1, c + 1).Value = head[c];
            ws.Row(1).Style.Font.Bold = true;
            ws.Row(1).Style.Fill.BackgroundColor = XLColor.FromHtml("#F1F1F2");
            var r = 2;
            foreach (var row in rows)
            {
                for (var c = 0; c < row.Length; c++)
                {
                    var cell = ws.Cell(r, c + 1);
                    switch (row[c])
                    {
                        case null: break;
                        case int i: cell.Value = i; break;
                        case decimal d: cell.Value = d; break;
                        case bool b: cell.Value = b ? "نعم" : ""; break;
                        case DateTime t: cell.Value = t.ToLocal().ToString("yyyy/MM/dd HH:mm"); break;
                        default: cell.Value = row[c]!.ToString(); break;
                    }
                }
                r++;
            }
            ws.SheetView.FreezeRows(1);
            ws.Columns().AdjustToContents(1, Math.Min(r, 300));
            foreach (var col in ws.ColumnsUsed()) if (col.Width > 60) col.Width = 60;
        }

        Sheet("المخزون", new[] { "المخزون", "الصنف", "اللون", "المجموع", "للطلب", "بالطريق", "التنبيه" },
            lines.Select(l => new object?[] { groups.GetValueOrDefault(l.Family, l.Family), l.Name,
                l.Color == "white" ? "أبيض" : l.Color == "grey" ? "سكني" : l.Color, l.Total, l.Ordered, l.OnWay, l.AlertAt }));
        Sheet("الرفوف", new[] { "الرف", "الموقع", "المنتج", "ربطة", "بالربطة", "المجموع" },
            shelves.Select(s => new object?[] { s.Shelf, s.Position, s.Product, s.BundleCount, s.UnitsPerBundle, s.BundleCount * s.UnitsPerBundle }));
        Sheet("Area Z", new[] { "المستودع", "المنتج", "ربطة", "بالربطة", "المجموع", "ملاحظة", "أُدخل" },
            areaZ.Select(a => new object?[] { a.Warehouse, a.Product, a.BundleCount, a.UnitsPerBundle, a.BundleCount * a.UnitsPerBundle, a.Notes, a.CreatedAt }));
        Sheet("مستودع الخشب", new[] { "كود", "الصنف", "المجموعة", "الكمية", "الوحدة", "بالربطة", "ملاحظة" },
            wood.Select(w => new object?[] { w.Code, w.DisplayName, w.Type, w.Quantity, w.Unit, w.PerBundle, w.Notes }));
        Sheet("المنتجات", new[] { "رقم", "المنتج", "الصنف", "مربوط بالمخزون" },
            products.Select(p => new object?[] { p.Id, p.Name, p.Category, p.StockItemId != null }));
        Sheet("حركات المخزون", new[] { "الوقت", "الصنف", "من", "إلى", "السبب", "بواسطة" },
            stockMoves.Select(m => new object?[] { m.CreatedAt, m.Line, m.TotalBefore, m.TotalAfter, m.Reason, m.UserName }));
        Sheet("حركات الخشب", new[] { "الوقت", "الصنف", "من", "إلى", "السبب", "بواسطة" },
            woodMoves.Select(m => new object?[] { m.CreatedAt, m.Item, m.Before, m.After, m.Reason, m.UserName }));
        Sheet("السجل", new[] { "الوقت", "القسم", "الحركة", "بواسطة" },
            activity.Select(a => new object?[] { a.CreatedAt, a.Area, a.Action, a.PerformedByName }));
        Sheet("المستخدمون", new[] { "اسم الدخول", "الاسم", "مسؤول", "فعّال", "يعدّل في" },
            users.Select(u => new object?[] { u.UserName, u.FullName, u.IsAdmin, u.IsActive, u.EditScope ?? "كل الأماكن" }));

        using var xlsx = new MemoryStream();
        wb.SaveAs(xlsx);

        // ── The raw data (every row, ids included) ──
        var data = new
        {
            createdAtUtc = DateTime.UtcNow,
            categories, products, stockGroups = stockGroups.Select(g => new { g.Id, g.Name, g.InCartons, g.SortOrder }),
            stockLines = lines.Select(l => new { l.Id, l.Family, l.Name, l.Color, l.DrawerType, l.Height, l.Length, l.SortOrder, l.Warehouse, l.Ordered, l.OnWay, l.Total, l.QtyText, l.AlertAt }),
            shelves, areaZWarehouses = zWarehouses.Select(w => new { w.Id, w.Name }), areaZ,
            wood = wood.Select(w => new { w.Id, w.Code, w.Name, w.Type, w.ThicknessMm, w.LengthCm, w.WidthCm, w.Color, w.Notes, w.Unit, w.PerBundle, w.Quantity, w.AlertAt, w.SortOrder }),
            users
        };

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e1 = archive.CreateEntry("النسخة الاحتياطية.xlsx", CompressionLevel.Optimal);
            await using (var s = e1.Open()) { xlsx.Position = 0; await xlsx.CopyToAsync(s, ct); }
            var e2 = archive.CreateEntry("data.json", CompressionLevel.Optimal);
            await using (var s = e2.Open())
                await JsonSerializer.SerializeAsync(s, data, new JsonSerializerOptions { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }, ct);
        }
        return zip.ToArray();
    }
}
