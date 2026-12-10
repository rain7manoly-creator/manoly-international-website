using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ManolyWarehouse.Domain.Entities;
using ManolyWarehouse.Infrastructure.Persistence;

namespace ManolyWarehouse.Infrastructure.Seeding;

/// <summary>
/// Loads the company stock list (Metro, SH, screws, Kent) into StockItems.
///
/// 1. First boot: stock-seed.json (Excel files of 3/11/2026) creates every line.
/// 2. Updates: each embedded stock-update-YYYY-MM-DD.json is applied once, in date
///    order, and recorded in StockImports. An update overwrites the numbers of the
///    lines it contains (matched by family + name + colour), adds any new lines,
///    and writes a StockMovement so the change shows in each line's history.
///    Lines not in the file are left as they are.
/// </summary>
public static class StockSeeder
{
    private const string ResourcePrefix = "ManolyWarehouse.Infrastructure.Seeding.";

    private sealed record Row(
        string family, string name, string? color, string? drawerType, int? height, int? length, int sortOrder,
        string? warehouseLabel, int? warehouse, int? shops, int? ordered, int? onWay, int? total,
        string? qtyText, string? extraJson);

    /// <summary>App product name (as on the warehouse map) → the stock line it is counted in.</summary>
    private sealed record Link(string product, string family, string name, string? color);
    private sealed record UpdateFile(List<Row> rows, List<Link>? links, string? reason);

    public static async Task SeedAsync(AppDbContext db, ILogger logger, CancellationToken ct = default)
    {
        if (!await db.StockItems.AnyAsync(ct))
        {
            var rows = await ReadAsync("stock-seed.json", ct);
            db.StockItems.AddRange(rows.Select(r => StockItem.Create(
                r.family, r.name, r.color, r.drawerType, r.height, r.length, r.sortOrder,
                r.warehouseLabel, r.warehouse, r.shops, r.ordered, r.onWay, r.total, r.qtyText, r.extraJson)));
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Seeded {Count} stock items from the Excel stock lists", rows.Count);
        }

        var updates = typeof(StockSeeder).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix + "stock-update-") && n.EndsWith(".json"))
            .Select(n => n[ResourcePrefix.Length..])
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        foreach (var file in updates)
        {
            if (await db.StockImports.AnyAsync(i => i.Name == file, ct)) continue;
            await ApplyUpdateAsync(db, file, logger, ct);
        }

        const string smirdexStep = "smirdex-from-area-z-2026-11-10";
        if (!await db.StockImports.AnyAsync(i => i.Name == smirdexStep, ct))
            await FillSmirdexFromAreaZAsync(db, smirdexStep, logger, ct);

        // Metro/SH/screws/Kent = what is in the warehouse (shelves + Area Z), with products linked by name
        const string matchStep = "match-warehouse-2026-11-10";
        if (!await db.StockImports.AnyAsync(i => i.Name == matchStep, ct))
        {
            var (linked, changed) = await ManolyWarehouse.Application.Services.StockService.MatchWithWarehouseAsync(db, null, "مطابقة", ct);
            db.StockImports.Add(StockImport.Create(matchStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Match with warehouse: {Linked} products linked, {Changed} stock lines set", linked, changed);
        }

        // Metro سلم height 12 is white in the warehouse (the Metro file listed it under سكني):
        // fix the colour, then link/match again so shelf F39 etc. show in the white column.
        const string metro12Step = "metro-12-white-2026-11-10";
        if (!await db.StockImports.AnyAsync(i => i.Name == metro12Step, ct))
        {
            var twelve = await db.StockItems.Where(s => s.Family == "metro" && s.Height == 12 && s.Color == "grey").ToListAsync(ct);
            foreach (var l in twelve)
            {
                l.SetColor("white");
                db.StockMovements.Add(StockMovement.Create(l, null, l.Total, l.Total, "اللون: أبيض (كان «سكني» في ملف ميترو)", null, "تصحيح"));
            }
            await db.SaveChangesAsync(ct);
            var (linked, changed) = await ManolyWarehouse.Application.Services.StockService.MatchWithWarehouseAsync(db, null, "مطابقة", ct);
            db.StockImports.Add(StockImport.Create(metro12Step));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Metro 12 → white: {Lines} lines; then {Linked} linked, {Changed} set", twelve.Count, linked, changed);
        }

        // Names in the app end with the carton size ("جرار ميترو سلم ابيض 55/12 *6"): match again with the fixed rule
        const string matchStep3 = "match-warehouse-2026-11-10c";
        if (!await db.StockImports.AnyAsync(i => i.Name == matchStep3, ct))
        {
            var (linked, changed) = await ManolyWarehouse.Application.Services.StockService.MatchWithWarehouseAsync(db, null, "مطابقة", ct);
            db.StockImports.Add(StockImport.Create(matchStep3));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Match (carton suffix): {Linked} products linked, {Changed} stock lines set", linked, changed);
        }

        // Products that were put into a new «أصناف أخرى» line although a real line exists for them
        // (e.g. F39's Metro سلم 12): move them back to the real line and drop the duplicate lines.
        const string mergeStep = "merge-other-lines-2026-11-10";
        if (!await db.StockImports.AnyAsync(i => i.Name == mergeStep, ct))
        {
            var all = await db.StockItems.ToListAsync(ct);
            var proper = all.Where(l => l.DrawerType != "أخرى").ToList();
            var others = all.Where(l => l.DrawerType == "أخرى").ToList();
            int moved = 0, removed = 0;
            foreach (var other in others)
            {
                var products = await db.Products.Where(p => p.StockItemId == other.Id).ToListAsync(ct);
                foreach (var p in products)
                {
                    var real = ManolyWarehouse.Application.Services.StockMatcher.Match(p.Name, proper);
                    if (real is null) continue;
                    p.LinkStock(real.Id, "import");
                    db.StockMovements.Add(StockMovement.Create(real, null, real.Total, real.Total,
                        $"رُبط «{p.Name}» هنا (كان في صنف جديد مكرر)", null, "تصحيح"));
                    moved++;
                }
                if (products.Count > 0 && products.All(p => p.StockItemId != other.Id))
                {
                    db.StockItems.Remove(other);   // its history goes with it; the real line has the numbers
                    removed++;
                }
            }
            await db.SaveChangesAsync(ct);
            var (linked, changed) = await ManolyWarehouse.Application.Services.StockService.MatchWithWarehouseAsync(db, null, "مطابقة", ct);
            db.StockImports.Add(StockImport.Create(mergeStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Merge other lines: {Moved} products moved, {Removed} duplicate lines removed, {Changed} lines set", moved, removed, changed);
        }

        // Second pass with the wider rule (names like "رول اسفنج 180"): fills only lines still empty
        const string smirdexStep2 = "smirdex-from-area-z-2026-11-10b";
        if (!await db.StockImports.AnyAsync(i => i.Name == smirdexStep2, ct))
            await FillSmirdexFromAreaZAsync(db, smirdexStep2, logger, ct, onlyEmpty: true);

        // محلات is not used: clear it. Lines with no shelf product carried it inside their total, so take it out there.
        const string shopsStep = "remove-shops-2026-11-14";
        if (!await db.StockImports.AnyAsync(i => i.Name == shopsStep, ct))
            await RemoveShopsAsync(db, shopsStep, logger, ct);

        // Metro stock kept in Area Z › Metro Warehouse (file "stock for metro", 14/11)
        const string metroZStep = "metro-area-z-2026-11-14";
        if (!await db.StockImports.AnyAsync(i => i.Name == metroZStep, ct))
            await LoadMetroAreaZAsync(db, metroZStep, logger, ct);

        // «جرار ميترو بوكس 40/17» was made as its own colourless line: it is the white 167-400 box
        const string box4017Step = "merge-metro-box-40-17-white-2026-11-14";
        if (!await db.StockImports.AnyAsync(i => i.Name == box4017Step, ct))
            await MergeColourlessMetroAsync(db, box4017Step, "عالي مع ماسورة", 167, 400, "white",
                n => n.Contains("بوكس") && (n.Contains("40/17") || n.Contains("17/40")), logger, ct);

        // The stock is only what is in the warehouse (shelves) or Area Z: unconnected lines go to 0
        const string whOnlyStep = "stock-is-warehouse-only-2026-11-16";
        if (!await db.StockImports.AnyAsync(i => i.Name == whOnlyStep, ct))
        {
            var r = await ManolyWarehouse.Application.Services.StockService.MatchWithWarehouseAsync(db, null, "المستودع فقط", ct);
            db.StockImports.Add(StockImport.Create(whOnlyStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Stock = warehouse only: linked {L}, changed {C}", r.Linked, r.Changed);
        }

        // Wissam: view only (can't edit anything, not admin)
        const string wissamStep = "user-wissam-view-only-2026-11-16";
        if (!await db.StockImports.AnyAsync(i => i.Name == wissamStep, ct))
        {
            var found = (await db.Users.ToListAsync(ct)).Where(u => new[] { "wissam", "wisam", "wesam", "weesam", "وسام" }.Any(n =>
                (u.UserName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase) || (u.FullName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
            if (found.Count == 1)
            {
                found[0].SetEditScope("view");
                var adminRole = await db.Roles.Where(r => r.Name == "Admin").Select(r => r.Id).FirstOrDefaultAsync(ct);
                var ur = await db.UserRoles.Where(x => x.UserId == found[0].Id && x.RoleId == adminRole).ToListAsync(ct);
                db.UserRoles.RemoveRange(ur);
                var workerRole = await db.Roles.Where(r => r.Name == "Worker").Select(r => r.Id).FirstOrDefaultAsync(ct);
                if (workerRole != null && !await db.UserRoles.AnyAsync(x => x.UserId == found[0].Id && x.RoleId == workerRole, ct))
                    db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<string> { UserId = found[0].Id, RoleId = workerRole });
            }
            db.StockImports.Add(StockImport.Create(wissamStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Wissam view only: {N} match(es) {Names}", found.Count, string.Join(",", found.Select(u => u.UserName)));
        }

        // Repair: a user left with no role (admin removed directly) gets the Worker role back,
        // and signs in fresh so the old admin sign-in isn't kept
        const string roleFixStep = "users-without-role-get-worker-2026-11-16";
        if (!await db.StockImports.AnyAsync(i => i.Name == roleFixStep, ct))
        {
            var workerRole = await db.Roles.Where(r => r.Name == "Worker").Select(r => r.Id).FirstOrDefaultAsync(ct);
            var noRole = await db.Users.Where(u => !db.UserRoles.Any(r => r.UserId == u.Id)).ToListAsync(ct);
            if (workerRole != null)
                foreach (var u in noRole)
                {
                    db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<string> { UserId = u.Id, RoleId = workerRole });
                    u.SecurityStamp = Guid.NewGuid().ToString();
                }
            db.StockImports.Add(StockImport.Create(roleFixStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Role repair: {N} user(s) given Worker", noRole.Count);
        }

        // The wood warehouse stock (file of the wood stock downstairs, count 23.12.2025)
        const string woodStep = "wood-stock-2025-12-23";
        if (!await db.StockImports.AnyAsync(i => i.Name == woodStep, ct))
            await LoadWoodAsync(db, woodStep, logger, ct);

        // New Area Z warehouse «مخزن اكسسوارات خزاين» with the cabinet accessories of تسعيرة 4386 + 4387 (30/11)
        const string accZStep = "accessories-area-z-2026-11-30";
        if (!await db.StockImports.AnyAsync(i => i.Name == accZStep, ct))
        {
            try { await LoadAccessoriesAreaZAsync(db, accZStep, logger, ct); }
            catch (Exception ex)
            {
                // Never stop the app from starting over this import: log it and try again next start
                logger.LogError(ex, "Accessories Area Z import failed");
                db.ChangeTracker.Clear();
            }
        }

        // New Area Z warehouse «مخزن سلال غسيل ونفايات وسوبر ماجيك» (تسعيرة 8631 + 8632, 1/12)
        const string binsZStep = "bins-area-z-2026-12-01";
        if (!await db.StockImports.AnyAsync(i => i.Name == binsZStep, ct))
        {
            try { await LoadBinsAreaZAsync(db, binsZStep, logger, ct); }
            catch (Exception ex)
            {
                logger.LogError(ex, "Bins Area Z import failed");
                db.ChangeTracker.Clear();
            }
        }

        // «سلال غسيل قلاب 450-48» is the existing «سلة غسيل ميترو(450W) قلاب»: move its Area Z count there, drop the duplicate
        const string kallabStep = "merge-kallab-450-2026-12-01";
        if (!await db.StockImports.AnyAsync(i => i.Name == kallabStep, ct))
        {
            try
            {
                var dup = await db.Products.FirstOrDefaultAsync(p => p.Name == "سلال غسيل قلاب 450-48" && p.CreatedBy == "import", ct);
                var real = (await db.Products.Where(p => p.Id != (dup == null ? 0 : dup.Id)).ToListAsync(ct))
                    .Where(p => { var n = p.Name.Replace(" ", "").ToLowerInvariant(); return n.Contains("غسيل") && n.Contains("قلاب") && n.Contains("450w"); })
                    .OrderBy(p => p.Id).FirstOrDefault();
                if (dup != null && real != null)
                {
                    foreach (var e in await db.AreaZInventory.Where(a => a.ProductId == dup.Id && !a.IsDispatched).ToListAsync(ct))
                    {
                        var target = await db.AreaZInventory.FirstOrDefaultAsync(a => a.ProductId == real.Id && a.WarehouseId == e.WarehouseId && !a.IsDispatched, ct);
                        if (target == null) db.AreaZInventory.Add(AreaZInventory.Create(real.Id, e.BundleCount, e.UnitsPerBundle, "import", e.WarehouseId, e.Notes));
                        else target.Update(e.BundleCount, e.UnitsPerBundle, target.Notes ?? e.Notes, "import");
                    }
                    await db.SaveChangesAsync(ct);
                    if (!await db.ShelfInventory.AnyAsync(si => si.ProductId == dup.Id, ct))
                    {
                        db.AreaZInventory.RemoveRange(await db.AreaZInventory.Where(a => a.ProductId == dup.Id).ToListAsync(ct));
                        db.Products.Remove(dup);
                    }
                }
                db.StockImports.Add(StockImport.Create(kallabStep));
                await db.SaveChangesAsync(ct);
                logger.LogWarning("Kallab merge: dup {Dup} → {Real}", dup?.Id, real?.Name);
            }
            catch (Exception ex) { logger.LogError(ex, "Kallab merge failed"); db.ChangeTracker.Clear(); }
        }

        // Stock «سلال النفايات والغسيل»: a line for every waste-bin / laundry-basket product, linked, = shelves + Area Z
        const string binsStockStep = "bins-stock-group-2026-12-01";
        if (!await db.StockImports.AnyAsync(i => i.Name == binsStockStep, ct))
        {
            try { await BuildBinsStockAsync(db, binsStockStep, logger, ct); }
            catch (Exception ex) { logger.LogError(ex, "Bins stock group failed"); db.ChangeTracker.Clear(); }
        }

        // Every product still outside the stock goes into one (by its name), 8/12
        // The 321200 Metro pipes (white / grey) belong in the Metro stock, with their products in the Metro category
        const string pipesStep = "move-321200-to-metro-2026-12-10";
        if (!await db.StockImports.AnyAsync(i => i.Name == pipesStep, ct))
        {
            try { await MovePipesToMetroAsync(db, pipesStep, logger, ct); }
            catch (Exception ex) { logger.LogError(ex, "Step {Step} failed", pipesStep); db.ChangeTracker.Clear(); }
        }

        const string connectAllStep = "connect-remaining-products-2026-12-08";
        if (!await db.StockImports.AnyAsync(i => i.Name == connectAllStep, ct))
        {
            try
            {
                var r = await ManolyWarehouse.Application.Services.StockAutoConnect.ConnectAsync(db, null, ct);
                db.StockImports.Add(StockImport.Create(connectAllStep));
                await db.SaveChangesAsync(ct);
                logger.LogWarning("Connect remaining: {P} products, {L} new lines; {G}", r.Products, r.Lines,
                    string.Join(" | ", r.PerGroup.OrderByDescending(x => x.Value).Select(x => $"{x.Key}: {x.Value}")));
            }
            catch (Exception ex) { logger.LogError(ex, "Connect remaining products failed"); db.ChangeTracker.Clear(); }
        }

        // Two staff accounts edit only the wood warehouse
        const string woodUsersStep = "users-wood-only-2026-11-24";
        if (!await db.StockImports.AnyAsync(i => i.Name == woodUsersStep, ct))
        {
            var users = await db.Users.ToListAsync(ct);
            var workerRole = await db.Roles.Where(r => r.Name == "Worker").Select(r => r.Id).FirstOrDefaultAsync(ct);
            var adminRole = await db.Roles.Where(r => r.Name == "Admin").Select(r => r.Id).FirstOrDefaultAsync(ct);
            var done = new List<string>();
            foreach (var names in new[] { new[] { "layal", "layyal", "lyal", "ليال" }, new[] { "hamza", "hamzeh", "hamzah", "حمزة", "حمزه" } })
            {
                var found = users.Where(u => names.Any(n => (u.UserName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase)
                    || (u.FullName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
                if (found.Count != 1) continue;
                var u = found[0];
                u.SetEditScope("wood");
                db.UserRoles.RemoveRange(await db.UserRoles.Where(x => x.UserId == u.Id && x.RoleId == adminRole).ToListAsync(ct));
                if (workerRole != null && !await db.UserRoles.AnyAsync(x => x.UserId == u.Id && x.RoleId == workerRole, ct))
                    db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<string> { UserId = u.Id, RoleId = workerRole });
                u.SecurityStamp = Guid.NewGuid().ToString();
                done.Add(u.UserName ?? u.Id);
            }
            db.StockImports.Add(StockImport.Create(woodUsersStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Wood-only users set: {Users}", string.Join(",", done));
        }

        // Mousa Shaheen: edits everywhere now
        const string mousaAllStep = "user-mousa-everywhere-2026-11-26";
        if (!await db.StockImports.AnyAsync(i => i.Name == mousaAllStep, ct))
        {
            var found = (await db.Users.ToListAsync(ct)).Where(u => new[] { "mousa", "moussa", "musa", "mosa", "موسى", "موسي" }.Any(n =>
                (u.UserName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase) || (u.FullName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
            if (found.Count > 1)
                found = found.Where(u => new[] { "shaheen", "shahin", "شاهين" }.Any(n =>
                    (u.UserName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase) || (u.FullName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
            if (found.Count == 1) { found[0].SetEditScope(null); found[0].SecurityStamp = Guid.NewGuid().ToString(); }
            db.StockImports.Add(StockImport.Create(mousaAllStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Everywhere: {N} match(es) {Users}", found.Count, string.Join(",", found.Select(u => u.UserName)));
        }

        // Mahmoud edits only the big warehouse (shelves); Mousa only Area Z
        const string scopeStep = "user-edit-scopes-2026-11-14";
        if (!await db.StockImports.AnyAsync(i => i.Name == scopeStep, ct))
        {
            var users = await db.Users.ToListAsync(ct);
            bool Is(ApplicationUser u, string[] names) => names.Any(n =>
                (u.UserName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase) || (u.FullName ?? "").Contains(n, StringComparison.OrdinalIgnoreCase));
            var mahmoud = users.Where(u => Is(u, new[] { "mahmoud", "mahmood", "mahmud", "محمود" })).ToList();
            var mousa = users.Where(u => Is(u, new[] { "mousa", "moussa", "musa", "mosa", "موسى", "موسي" })).ToList();
            if (mahmoud.Count == 1) mahmoud[0].SetEditScope("warehouse");
            if (mousa.Count == 1) mousa[0].SetEditScope("areaz");
            db.StockImports.Add(StockImport.Create(scopeStep));
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Edit scopes: mahmoud matches {M} ({MN}), mousa matches {S} ({SN})",
                mahmoud.Count, string.Join(",", mahmoud.Select(u => u.UserName)), mousa.Count, string.Join(",", mousa.Select(u => u.UserName)));
        }
    }

    private static async Task RemoveShopsAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct)
    {
        var lines = await db.StockItems.Where(s => s.Shops != null).ToListAsync(ct);
        var linked = (await db.Products.Where(p => p.StockItemId != null).Select(p => p.StockItemId!.Value).Distinct().ToListAsync(ct)).ToHashSet();
        var changed = 0;
        foreach (var line in lines)
        {
            var shops = line.Shops ?? 0;
            var before = line.Total;
            // Linked lines already count only shelves + Area Z; unlinked ones had محلات inside the total
            var after = !linked.Contains(line.Id) && before.HasValue && shops != 0 ? before - shops : before;
            line.SetValues(line.Warehouse, null, line.Ordered, line.OnWay, after, "import");
            if (before != after)
            {
                db.StockMovements.Add(StockMovement.Create(line, after - before, before, after, "حذف «محلات» من المخزون", null, "import"));
                changed++;
            }
        }
        db.StockImports.Add(StockImport.Create(step));
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Remove shops: cleared {Count} lines, {Changed} totals changed", lines.Count, changed);
    }

    /// <summary>Moves the products of colourless Metro lines matching <paramref name="match"/> onto the real line,
    /// sets that line to shelves + Area Z of all its products, and deletes the extra lines.</summary>
    private static async Task MergeColourlessMetroAsync(AppDbContext db, string step, string type, int height, int length,
        string color, Func<string, bool> match, ILogger logger, CancellationToken ct)
    {
        var target = await db.StockItems.FirstOrDefaultAsync(s => s.Family == "metro" && s.DrawerType == type
            && s.Height == height && s.Length == length && s.Color == color, ct);
        var extras = (await db.StockItems.Where(s => s.Family == "metro" && s.Color == null).ToListAsync(ct))
            .Where(s => match(System.Text.RegularExpressions.Regex.Replace(s.Name, @"\s+", " "))).ToList();
        var moved = 0;
        if (target != null && extras.Count > 0)
        {
            var ids = extras.Select(e => e.Id).ToList();
            foreach (var p in await db.Products.Where(p => p.StockItemId != null && ids.Contains(p.StockItemId.Value)).ToListAsync(ct))
            {
                p.LinkStock(target.Id, "import");
                moved++;
            }
            db.StockItems.RemoveRange(extras);
            await db.SaveChangesAsync(ct);

            var shelf = await db.ShelfInventory.Where(si => si.Product.StockItemId == target.Id)
                .SumAsync(si => (int?)(si.BundleCount * si.UnitsPerBundle), ct) ?? 0;
            var z = await db.AreaZInventory.Where(a => !a.IsDispatched && a.Product.StockItemId == target.Id)
                .SumAsync(a => (int?)(a.BundleCount * a.UnitsPerBundle), ct) ?? 0;
            var before = target.Total;
            target.SetValues(shelf + z, target.Shops, target.Ordered, target.OnWay, shelf + z, "import");
            if (before != shelf + z)
                db.StockMovements.Add(StockMovement.Create(target, shelf + z - before, before, shelf + z,
                    $"دُمج «{string.Join("، ", extras.Select(e => e.Name))}» في هذا الصنف", null, "import"));
        }
        db.StockImports.Add(StockImport.Create(step));
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Merge colourless metro ({Step}): {Lines} lines removed, {Moved} products moved, target {Target}",
            step, extras.Count, moved, target?.Id);
    }

    private static async Task MovePipesToMetroAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct)
    {
        var rx = new System.Text.RegularExpressions.Regex(@"(?<!\d)321200(?!\d)");
        var lines = (await db.StockItems.Where(s => s.Family != "metro" && s.Family != "metro-code").ToListAsync(ct))
            .Where(s => rx.IsMatch(s.Name)).ToList();
        var metroIds = await db.StockItems.Where(s => s.Family == "metro").Select(s => s.Id).ToListAsync(ct);
        var metroCat = await db.Products.Where(p => p.StockItemId != null && metroIds.Contains(p.StockItemId.Value))
            .GroupBy(p => p.CategoryId).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefaultAsync(ct);
        var sort = (await db.StockItems.Where(s => s.Family == "metro").MaxAsync(s => (int?)s.SortOrder, ct) ?? 0) + 1;
        int moved = 0, recat = 0;
        foreach (var grp in lines.GroupBy(s => s.Name.Contains("سكني") || s.Name.Contains("رمادي") ? "grey" : "white"))
        {
            var target = grp.OrderBy(s => s.Id).First();
            var extras = grp.Where(s => s.Id != target.Id).ToList();
            target.MoveToFamily("metro", sort++);
            // no colour field: listed by name in Metro «أصناف أخرى» (coloured lines are size tables)
            target.Rename("مواسير Metro 321200 — " + (grp.Key == "grey" ? "سكني" : "أبيض"));
            target.SetColor(null);
            var ids = grp.Select(s => s.Id).ToList();
            foreach (var p in await db.Products.Where(p => p.StockItemId != null && ids.Contains(p.StockItemId.Value)).ToListAsync(ct))
            {
                if (p.StockItemId != target.Id) p.LinkStock(target.Id, "import");
                if (metroCat != null && p.CategoryId != metroCat) { p.Update(p.Name, metroCat.Value, "import"); recat++; }
                moved++;
            }
            db.StockItems.RemoveRange(extras);
            await db.SaveChangesAsync(ct);

            var shelf = await db.ShelfInventory.Where(si => si.Product.StockItemId == target.Id)
                .SumAsync(si => (int?)(si.BundleCount * si.UnitsPerBundle), ct) ?? 0;
            var z = await db.AreaZInventory.Where(a => !a.IsDispatched && a.Product.StockItemId == target.Id)
                .SumAsync(a => (int?)(a.BundleCount * a.UnitsPerBundle), ct) ?? 0;
            var before = target.Total;
            target.SetValues(shelf + z, target.Shops, target.Ordered, target.OnWay, shelf + z, "import");
            if (before != shelf + z)
                db.StockMovements.Add(StockMovement.Create(target, shelf + z - before, before, shelf + z,
                    "نُقل إلى مخزون ميترو" + (extras.Count > 0 ? " ودُمج مع «" + string.Join("، ", extras.Select(e => e.Name)) + "»" : ""), null, "import"));
        }
        db.StockImports.Add(StockImport.Create(step));
        await db.SaveChangesAsync(ct);
        logger.LogWarning("321200 pipes: {Lines} lines → metro, {Moved} products, {Recat} recategorised to {Cat}", lines.Count, moved, recat, metroCat);
    }

    private record WoodRowJson(string? code, string name, string type, string unit, decimal qty, string? perBundle,
        decimal? thickness, decimal? length, decimal? width, string? notes, int sort);

    /// <summary>Each line of the file: an item with the same code takes the file's quantity; others are added.</summary>
    private static async Task LoadWoodAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct)
    {
        await using var stream = typeof(StockSeeder).Assembly.GetManifestResourceStream(ResourcePrefix + step + ".json")
            ?? throw new InvalidOperationException($"{step}.json missing");
        var rows = await JsonSerializer.DeserializeAsync<List<WoodRowJson>>(stream, cancellationToken: ct) ?? new();
        var existing = await db.WoodItems.ToListAsync(ct);
        int added = 0, updated = 0;
        foreach (var r in rows)
        {
            var w = existing.FirstOrDefault(x => r.code != null && x.Code == r.code) ?? existing.FirstOrDefault(x => x.Name == r.name);
            if (w == null)
            {
                w = WoodItem.Create(r.type, r.thickness, r.length, r.width, null, r.notes, r.qty, r.code, r.name, r.unit, r.perBundle, r.sort);
                db.WoodItems.Add(w);
                await db.SaveChangesAsync(ct);
                db.WoodMovements.Add(WoodMovement.Create(w.Id, 0, w.Quantity, "من ملف مخزون الخشب (جرد 23.12.2025)", null, "استيراد"));
                added++;
            }
            else
            {
                var before = w.Quantity;
                w.SetIdentity(r.code, r.name, r.unit, r.perBundle);
                w.SetQuantity(r.qty);
                if (before != w.Quantity)
                    db.WoodMovements.Add(WoodMovement.Create(w.Id, before, w.Quantity, "من ملف مخزون الخشب (جرد 23.12.2025)", null, "استيراد"));
                updated++;
            }
        }
        db.StockImports.Add(StockImport.Create(step));
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Wood stock: {Added} added, {Updated} updated", added, updated);
    }

    private record AccRow(string name, List<string> codes, int qty);

    private static async Task LoadAccessoriesAreaZAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct)
    {
        await using var stream = typeof(StockSeeder).Assembly.GetManifestResourceStream(ResourcePrefix + step + ".json")
            ?? throw new InvalidOperationException($"{step}.json missing");
        var rows = await JsonSerializer.DeserializeAsync<List<AccRow>>(stream, cancellationToken: ct) ?? new();
        const string whName = "مخزن اكسسوارات خزاين";
        const string note = "تسعيرة 4386 + 4387 — 30/11/2026";

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // 1. The Area Z warehouse (created if it isn't there yet)
            var warehouses = await db.AreaZWarehouses.ToListAsync(ct);
            var wh = warehouses.FirstOrDefault(w => w.Name.Trim() == whName);
            if (wh == null)
            {
                wh = AreaZWarehouse.Create(whName, (warehouses.Max(w => (int?)w.SortOrder) ?? 0) + 1);
                db.AreaZWarehouses.Add(wh);
                await db.SaveChangesAsync(ct);
            }

            // 2. The accessories category: an existing «اكسسوارات / إكسسوارات / اكسسورات…» one, else a new «اكسسوارات»
            static string Norm(string t) => t.Replace("أ", "ا").Replace("إ", "ا").Replace("آ", "ا").Replace(" ", "").Trim();
            var categories = await db.Categories.ToListAsync(ct);
            var cat = categories.FirstOrDefault(c => Norm(c.Name) == "اكسسوارات")
                   ?? categories.FirstOrDefault(c => Norm(c.Name).StartsWith("اكسس"))
                   ?? categories.FirstOrDefault(c => Norm(c.Name).Contains("اكسس"));
            if (cat == null)
            {
                cat = Category.Create("اكسسوارات", "import");
                db.Categories.Add(cat);
                await db.SaveChangesAsync(ct);
            }

            // 3. Each item: the product that already carries its code (or has the same name), else a new product
            var products = await db.Products.ToListAsync(ct);
            static bool HasCode(string name, string code) =>
                System.Text.RegularExpressions.Regex.IsMatch(name, $"(?<![0-9A-Za-z]){System.Text.RegularExpressions.Regex.Escape(code)}(?![0-9A-Za-z])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            int created = 0, found = 0, moved = 0, added = 0, updated = 0;
            foreach (var r in rows)
            {
                if (r.qty <= 0) continue;
                var product = r.codes.Count > 0
                    ? products.Where(p => r.codes.Any(c => HasCode(p.Name, c)))
                              .OrderBy(p => p.CategoryId == cat.Id ? 0 : 1).ThenBy(p => p.Id).FirstOrDefault()
                    : null;
                product ??= products.FirstOrDefault(p => Norm(p.Name) == Norm(r.name));
                if (product == null)
                {
                    product = Product.Create(r.name, cat.Id, "import");
                    db.Products.Add(product);
                    products.Add(product);
                    created++;
                }
                else
                {
                    found++;
                    if (product.CategoryId != cat.Id
                        && !products.Any(p => p.Id != product.Id && p.CategoryId == cat.Id && p.Name == product.Name))
                    {
                        product.Update(product.Name, cat.Id, "import");   // all of these sit under accessories
                        moved++;
                    }
                }
                await db.SaveChangesAsync(ct);

                // Set (not add): one active entry per product in this warehouse, counted in single pieces
                var entry = await db.AreaZInventory.FirstOrDefaultAsync(a => a.ProductId == product.Id && a.WarehouseId == wh.Id && !a.IsDispatched, ct);
                if (entry == null)
                {
                    db.AreaZInventory.Add(AreaZInventory.Create(product.Id, r.qty, 1, "import", wh.Id, note));
                    added++;
                }
                else
                {
                    entry.Update(r.qty, 1, entry.Notes ?? note, "import");
                    updated++;
                }
                await db.SaveChangesAsync(ct);
            }

            db.StockImports.Add(StockImport.Create(step));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogWarning("Accessories Area Z «{W}» in category «{C}»: {Created} new product(s), {Found} existing ({Moved} moved to the category), {Added} entries added, {Updated} updated",
                wh.Name, cat.Name, created, found, moved, added, updated);
        });
    }

    private static async Task BuildBinsStockAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct)
    {
        static string N(string t) => t.Replace("أ", "ا").Replace("إ", "ا").Replace("آ", "ا").Replace("ة", "ه").Replace("ى", "ي").Replace(" ", "");

        // The group: one already made with this meaning (سلال + نفايات/غسيل), else a new one, counted in pieces
        var groups = await db.StockGroups.ToListAsync(ct);
        var group = groups.FirstOrDefault(g => N(g.Name).Contains("سلال") && (N(g.Name).Contains("نفايات") || N(g.Name).Contains("غسيل")));
        if (group == null)
        {
            group = StockGroup.Create("سلال النفايات والغسيل", false, (groups.Max(g => (int?)g.SortOrder) ?? 0) + 1);
            db.StockGroups.Add(group);
            await db.SaveChangesAsync(ct);
        }
        var family = group.Key;

        // Every waste-bin and laundry-basket product
        var products = (await db.Products.ToListAsync(ct))
            .Where(p => { var n = N(p.Name); return (n.Contains("نفايات") || n.Contains("غسيل")) && (n.Contains("سله") || n.Contains("سلال")); })
            .OrderBy(p => N(p.Name).Contains("غسيل") ? 1 : 0).ThenBy(p => p.Name).ToList();
        var existing = await db.StockItems.Where(s => s.Family == family).ToListAsync(ct);
        var sort = (await db.StockItems.MaxAsync(s => (int?)s.SortOrder, ct) ?? 0);
        int made = 0, linked = 0, skipped = 0;
        foreach (var p in products)
        {
            if (p.StockItemId != null && !existing.Any(l => l.Id == p.StockItemId)) { skipped++; continue; }   // already counted in another stock
            var line = existing.FirstOrDefault(l => l.Id == p.StockItemId) ?? existing.FirstOrDefault(l => l.Name == p.Name.Trim());
            if (line == null)
            {
                line = StockItem.Create(family, p.Name.Trim(), null, null, null, null, ++sort, null, null, null, null, null, 0, null, null);
                db.StockItems.Add(line);
                await db.SaveChangesAsync(ct);
                existing.Add(line);
                made++;
            }
            if (p.StockItemId != line.Id) { p.LinkStock(line.Id, "import"); linked++; }
        }
        await db.SaveChangesAsync(ct);

        // Each line = what is on the shelves + in Area Z, in pieces
        foreach (var line in existing)
        {
            var shelf = await db.ShelfInventory.Where(si => si.Product.StockItemId == line.Id).SumAsync(si => (int?)(si.BundleCount * si.UnitsPerBundle), ct) ?? 0;
            var z = await db.AreaZInventory.Where(a => !a.IsDispatched && a.Product.StockItemId == line.Id).SumAsync(a => (int?)(a.BundleCount * a.UnitsPerBundle), ct) ?? 0;
            var before = line.Total;
            if (before == shelf + z) continue;
            line.SetValues(line.Warehouse, null, line.Ordered, line.OnWay, shelf + z, "import");
            db.StockMovements.Add(StockMovement.Create(line, shelf + z - (before ?? 0), before, shelf + z, "سلال النفايات والغسيل: من الرفوف و Area Z", null, "import"));
        }
        db.StockImports.Add(StockImport.Create(step));
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Bins stock «{G}»: {P} products, {M} lines made, {L} linked, {S} already in another stock", group.Name, products.Count, made, linked, skipped);
    }

    private record BinRow(string name, string type, List<string> codes, string? color, int qty);

    /// <summary>
    /// Waste bins, laundry baskets and Super Magic into a new Area Z warehouse. An item is the existing product
    /// whose name has its type (نفايات / غسيل / سوبر ماجيك), every code (20AS, 400-35W, دوم + 20+20…) as a whole
    /// word, and its colour; otherwise a new product under «سلال». Counted in single pieces; set, not added.
    /// </summary>
    private static async Task LoadBinsAreaZAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct)
    {
        await using var stream = typeof(StockSeeder).Assembly.GetManifestResourceStream(ResourcePrefix + step + ".json")
            ?? throw new InvalidOperationException($"{step}.json missing");
        var rows = await JsonSerializer.DeserializeAsync<List<BinRow>>(stream, cancellationToken: ct) ?? new();
        const string whName = "مخزن سلال غسيل ونفايات وسوبر ماجيك";
        const string note = "تسعيرة 8631 + 8632 — 1/12/2026";

        static string Norm(string t) => t.ToLowerInvariant()
            .Replace("أ", "ا").Replace("إ", "ا").Replace("آ", "ا").Replace("ة", "ه").Replace("ى", "ي")
            // the sheets say جرانيت, the catalogue says سكني; Glass is زجاج
            .Replace("غرانيت", "سكني").Replace("جرانيت", "سكني").Replace("granite", "سكني").Replace("white", "ابيض")
            .Replace("glass", "زجاج")
            .Replace("super magic", "سوبرماجيك").Replace("supermagic", "سوبرماجيك").Replace("سوبر ماجيك", "سوبرماجيك")
            .Replace("جلاس", "زجاج").Replace(" ", "");
        static bool HasWord(string normName, string token)
        {
            var t = System.Text.RegularExpressions.Regex.Escape(Norm(token));
            return System.Text.RegularExpressions.Regex.IsMatch(normName, $"(?<![0-9a-z]){t}(?![0-9a-z])");
        }

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            var warehouses = await db.AreaZWarehouses.ToListAsync(ct);
            var wh = warehouses.FirstOrDefault(w => w.Name.Trim() == whName);
            if (wh == null)
            {
                wh = AreaZWarehouse.Create(whName, (warehouses.Max(w => (int?)w.SortOrder) ?? 0) + 1);
                db.AreaZWarehouses.Add(wh);
                await db.SaveChangesAsync(ct);
            }

            // «سلال»: an existing one (سلال / سلة…), else a new one
            var categories = await db.Categories.ToListAsync(ct);
            var cat = categories.FirstOrDefault(c => Norm(c.Name) == "سلال")
                   ?? categories.FirstOrDefault(c => Norm(c.Name).StartsWith("سلال") || Norm(c.Name).StartsWith("سله"));
            if (cat == null)
            {
                cat = Category.Create("سلال", "import");
                db.Categories.Add(cat);
                await db.SaveChangesAsync(ct);
            }

            var products = await db.Products.ToListAsync(ct);
            int created = 0, found = 0, added = 0, updated = 0;
            var log = new List<string>();
            foreach (var r in rows)
            {
                if (r.qty <= 0) continue;
                var product = products
                    .Where(p => { var n = Norm(p.Name);
                        return n.Contains(Norm(r.type)) && r.codes.All(c => HasWord(n, c)) && (r.color == null || n.Contains(Norm(r.color))); })
                    .OrderBy(p => p.CategoryId == cat.Id ? 0 : 1).ThenBy(p => p.Name.Length).ThenBy(p => p.Id)
                    .FirstOrDefault()
                    ?? products.FirstOrDefault(p => Norm(p.Name) == Norm(r.name));
                if (product == null)
                {
                    product = Product.Create(r.name, cat.Id, "import");
                    db.Products.Add(product);
                    products.Add(product);
                    created++;
                    log.Add($"+ {r.name}");
                }
                else { found++; log.Add($"= {r.name} → {product.Name}"); }
                await db.SaveChangesAsync(ct);

                var entry = await db.AreaZInventory.FirstOrDefaultAsync(a => a.ProductId == product.Id && a.WarehouseId == wh.Id && !a.IsDispatched, ct);
                if (entry == null) { db.AreaZInventory.Add(AreaZInventory.Create(product.Id, r.qty, 1, "import", wh.Id, note)); added++; }
                else { entry.Update(r.qty, 1, entry.Notes ?? note, "import"); updated++; }
                await db.SaveChangesAsync(ct);
            }

            db.StockImports.Add(StockImport.Create(step));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogWarning("Bins Area Z «{W}» / «{C}»: {Created} new, {Found} existing, {Added} added, {Updated} updated\n{Log}",
                wh.Name, cat.Name, created, found, added, updated, string.Join("\n", log));
        });
    }

    private record MetroZRow(string kind, int height, int length, string color, int cartons, int drawers, int perCarton);

    private static async Task LoadMetroAreaZAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct)
    {
        await using var stream = typeof(StockSeeder).Assembly.GetManifestResourceStream(ResourcePrefix + step + ".json")
            ?? throw new InvalidOperationException($"{step}.json missing");
        var rows = await JsonSerializer.DeserializeAsync<List<MetroZRow>>(stream, cancellationToken: ct) ?? new();

        // The Area Z warehouse "Metro Warehouse" (created if it isn't there yet)
        var warehouses = await db.AreaZWarehouses.ToListAsync(ct);
        var wh = warehouses.FirstOrDefault(w => w.Name.Trim().Equals("Metro Warehouse", StringComparison.OrdinalIgnoreCase))
              ?? warehouses.FirstOrDefault(w => w.Name.Contains("metro", StringComparison.OrdinalIgnoreCase) || w.Name.Contains("ميترو"));
        if (wh == null)
        {
            wh = AreaZWarehouse.Create("Metro Warehouse", (warehouses.Max(w => (int?)w.SortOrder) ?? 0) + 1);
            db.AreaZWarehouses.Add(wh);
            await db.SaveChangesAsync(ct);
        }

        var lines = await db.StockItems.Where(s => s.Family == "metro" && s.Color != null && s.DrawerType != null).ToListAsync(ct);
        string Kind(string t) => t.Replace(" مع ماسورة", "").Trim();
        var products = await db.Products.Where(p => p.StockItemId != null).ToListAsync(ct);
        var metroCategory = products.Where(p => lines.Any(l => l.Id == p.StockItemId)).GroupBy(p => p.CategoryId)
            .OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefault();

        int added = 0, updated = 0, created = 0; var missing = new List<string>();
        foreach (var r in rows)
        {
            var line = lines.FirstOrDefault(l => Kind(l.DrawerType!) == r.kind && l.Height == r.height && l.Length == r.length && l.Color == r.color);
            if (line == null) { missing.Add($"{r.kind} {r.height}-{r.length} {r.color}"); continue; }

            // The product the Area Z entry belongs to: the line's own product (Arabic-named one first)
            var product = products.Where(p => p.StockItemId == line.Id)
                .OrderBy(p => p.Name.Contains("ميترو") ? 0 : 1).ThenBy(p => p.Id).FirstOrDefault();
            if (product == null)
            {
                if (metroCategory == null) { missing.Add(line.DisplayName); continue; }
                var color = r.color == "white" ? "ابيض" : "سكني";
                var h = r.height == 84 ? "8.5" : r.height == 167 ? "17" : r.height == 199 ? "20" : r.height.ToString();
                var kindWord = r.kind.StartsWith("سلم") ? "سلم" : r.kind.StartsWith("زجاج") ? "زجاج" : "بوكس";
                product = Product.Create($"جرار ميترو {kindWord} {color} {r.length / 10}/{h}", metroCategory.Value, "import");
                db.Products.Add(product);
                await db.SaveChangesAsync(ct);
                product.LinkStock(line.Id, "import");
                products.Add(product);
                // Now linked, the line follows the warehouse: shelves (none) + Area Z (added below)
                var before = line.Total;
                line.SetValues(0, null, line.Ordered, line.OnWay, 0, "import");
                if (before != 0)
                    db.StockMovements.Add(StockMovement.Create(line, 0 - before, before, 0, "رُبط بمنتج جديد — المجموع من المستودع و Area Z", null, "import"));
                await db.SaveChangesAsync(ct);
                created++;
            }

            // Set (not add): an entry already in Metro Warehouse for this product takes the file's number
            var entry = await db.AreaZInventory.FirstOrDefaultAsync(a => a.ProductId == product.Id && a.WarehouseId == wh.Id && !a.IsDispatched, ct);
            if (entry == null)
            {
                db.AreaZInventory.Add(AreaZInventory.Create(product.Id, r.cartons, r.perCarton, "import", wh.Id, "stock for metro 14/11"));
                added++;
            }
            else
            {
                entry.Update(r.cartons, r.perCarton, entry.Notes ?? "stock for metro 14/11", "import");
                updated++;
            }
            await db.SaveChangesAsync(ct);   // the stock sync adds the drawers to the line's total
        }

        db.StockImports.Add(StockImport.Create(step));
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Metro Area Z: {Added} added, {Updated} updated, {Created} products created, missing: {Missing}",
            added, updated, created, string.Join(" | ", missing));
    }

    private static async Task ApplyUpdateAsync(AppDbContext db, string file, ILogger logger, CancellationToken ct)
    {
        var (rows, links, reasonText) = await ReadUpdateAsync(file, ct);
        var reason = reasonText ?? $"تحديث من ملفات Excel {DateLabel(file)}";
        var items = await db.StockItems.ToListAsync(ct);
        // The same code can appear on more than one line (e.g. G-1321200W twice), so lines
        // with the same key are matched in file order.
        var byKey = items.OrderBy(i => i.SortOrder).GroupBy(i => Key(i.Family, i.Name, i.Color))
            .ToDictionary(g => g.Key, g => new Queue<StockItem>(g));
        var nextSort = items.Count == 0 ? 1 : items.Max(i => i.SortOrder) + 1;
        int changed = 0, added = 0;

        foreach (var r in rows)
        {
            if (byKey.TryGetValue(Key(r.family, r.name, r.color), out var queue) && queue.TryDequeue(out var item))
            {
                var same = item.Warehouse == r.warehouse && item.Shops == r.shops && item.Ordered == r.ordered
                           && item.OnWay == r.onWay && item.Total == r.total && item.QtyText == r.qtyText;
                var before = item.Total;
                item.SetValues(r.warehouse, r.shops, r.ordered, r.onWay, r.total, "import");
                item.SetFileData(r.qtyText, r.extraJson);
                if (!same)
                {
                    changed++;
                    db.StockMovements.Add(StockMovement.Create(item,
                        before.HasValue && r.total.HasValue ? r.total - before : null,
                        before, r.total, reason, null, "ملف Excel"));
                }
            }
            else
            {
                db.StockItems.Add(StockItem.Create(
                    r.family, r.name, r.color, r.drawerType, r.height, r.length, nextSort++,
                    r.warehouseLabel, r.warehouse, r.shops, r.ordered, r.onWay, r.total, r.qtyText, r.extraJson));
                added++;
            }
        }

        // Numbers first, so linking below never moves stock (links only affect future shelf changes)
        await db.SaveChangesAsync(ct);

        // Link app products to their stock line by name (only products not linked yet)
        var linked = 0;
        if (links.Count > 0)
        {
            var target = links
                .GroupBy(l => NormName(l.product))
                .ToDictionary(g => g.Key, g => g.First());
            var lines = (await db.StockItems.OrderBy(i => i.SortOrder).ToListAsync(ct))
                .GroupBy(i => Key(i.Family, i.Name, i.Color))
                .ToDictionary(g => g.Key, g => g.First());
            var products = await db.Products.Where(p => p.StockItemId == null).ToListAsync(ct);
            foreach (var p in products)
            {
                if (!target.TryGetValue(NormName(p.Name), out var l)) continue;
                if (!lines.TryGetValue(Key(l.family, l.name, l.color), out var line)) continue;
                p.LinkStock(line.Id, "import");
                linked++;
            }
        }

        db.StockImports.Add(StockImport.Create(file));
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Applied {File}: {Changed} stock lines updated, {Added} added, {Linked} products linked",
            file, changed, added, linked);
    }

    // Same rule the link list was built with: "حرار" typo, spacing and case don't matter
    private static string NormName(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s.Replace("حرار", "جرار"), @"\s+", " ").Trim().ToLowerInvariant();

    private static async Task<(List<Row> Rows, List<Link> Links, string? Reason)> ReadUpdateAsync(string file, CancellationToken ct)
    {
        await using var stream = typeof(StockSeeder).Assembly.GetManifestResourceStream(ResourcePrefix + file)
            ?? throw new InvalidOperationException($"{file} is missing from the build.");
        var doc = await JsonSerializer.DeserializeAsync<UpdateFile>(stream, cancellationToken: ct)
            ?? throw new InvalidOperationException($"{file} is empty.");
        return (doc.rows, doc.links ?? new(), doc.reason);
    }

    private static readonly int[] PaperGrits = { 40, 60, 80, 100, 120, 150, 180, 220, 240, 280, 320, 400 };
    private static readonly int[] SpongeGrits = { 120, 150, 180, 220, 240, 320, 400 };

    /// <summary>
    /// One time: Smirdex lines take their numbers (cartons) from what is in Area Z now,
    /// and those Area Z products are linked so later Area Z changes move the Smirdex stock.
    /// A product counts as Smirdex when its name mentions حف / smirdex / سميردكس / سنفرة;
    /// اسفنج or رول in the name means a sponge roll; the grit (P40, 120 …) picks the line.
    /// </summary>
    private static async Task FillSmirdexFromAreaZAsync(AppDbContext db, string step, ILogger logger, CancellationToken ct,
        bool onlyEmpty = false)
    {
        var lines = await db.StockItems.Where(s => s.Family == "smirdex").ToListAsync(ct);
        var allLines = lines;
        if (onlyEmpty) lines = lines.Where(l => l.Total == null).ToList();
        var entries = await db.AreaZInventory.Where(a => !a.IsDispatched)
            .Select(a => new { a.ProductId, a.Product.Name, a.BundleCount }).ToListAsync(ct);

        var sums = new Dictionary<StockItem, (int Cartons, List<string> Names, HashSet<int> Products)>();
        foreach (var e in entries)
        {
            var line = MatchSmirdex(e.Name, allLines);
            if (line is null || !lines.Contains(line)) continue;
            if (!sums.TryGetValue(line, out var acc)) acc = (0, new List<string>(), new HashSet<int>());
            acc.Cartons += e.BundleCount;
            if (!acc.Names.Contains(e.Name)) acc.Names.Add(e.Name);
            acc.Products.Add(e.ProductId);
            sums[line] = acc;
        }

        foreach (var (line, acc) in sums)
        {
            var before = line.Total;
            line.SetValues(line.Warehouse, line.Shops, line.Ordered, line.OnWay, acc.Cartons, "import");
            var reason = $"من منطقة Z: {string.Join("، ", acc.Names.Select(n => $"«{n}»"))}";
            db.StockMovements.Add(StockMovement.Create(line, acc.Cartons - (before ?? 0), before, acc.Cartons,
                reason.Length > 300 ? reason[..300] : reason, null, "منطقة Z"));
            var products = await db.Products.Where(p => acc.Products.Contains(p.Id) && p.StockItemId == null).ToListAsync(ct);
            foreach (var p in products) p.LinkStock(line.Id, "import");
        }

        db.StockImports.Add(StockImport.Create(step));
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Smirdex from Area Z: {Lines} lines filled from {Entries} Area Z entries", sums.Count, sums.Values.Sum(v => v.Names.Count));
    }

    internal static StockItem? MatchSmirdex(string productName, IReadOnlyList<StockItem> lines)
    {
        var n = productName.ToLowerInvariant();
        foreach (var (ar, d) in new[] { ('٠', '0'), ('١', '1'), ('٢', '2'), ('٣', '3'), ('٤', '4'), ('٥', '5'), ('٦', '6'), ('٧', '7'), ('٨', '8'), ('٩', '9') })
            n = n.Replace(ar, d);
        var sponge = n.Contains("سفنج") || n.Contains("sponge");   // اسفنج / إسفنج / اسفنجة
        var isSmirdex = sponge || n.Contains("حف") || n.Contains("smirdex") || n.Contains("سميردكس")
                        || n.Contains("سمردكس") || n.Contains("سنفر");
        if (!isSmirdex) return null;
        sponge = sponge || n.Contains("رول");

        // Prefer an explicit "P120"; otherwise the first number that is a known grit
        int? grit = null;
        var p = System.Text.RegularExpressions.Regex.Match(n, @"p\s*(\d{2,3})");
        if (p.Success) grit = int.Parse(p.Groups[1].Value);
        else
        {
            var allowed = sponge ? SpongeGrits : PaperGrits;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(n, @"\d{2,3}"))
                if (allowed.Contains(int.Parse(m.Value))) { grit = int.Parse(m.Value); break; }
        }
        if (grit is null) return null;
        var name = sponge ? $"رول اسفنج حف {grit}" : $"ورق حف P{grit}";
        return lines.FirstOrDefault(l => l.Name == name);
    }

    private static string Key(string family, string name, string? color) => $"{family}|{name}|{color}";

    // "stock-update-2026-11-10.json" (or "…-10b.json", a second update that day) → "10/11/2026"
    private static string DateLabel(string file)
    {
        var parts = file.Replace("stock-update-", "").Replace(".json", "").TrimEnd('a', 'b', 'c', 'd').Split('-');
        return parts.Length == 3 ? $"{parts[2].TrimStart('0')}/{parts[1].TrimStart('0')}/{parts[0]}" : file;
    }

    private static async Task<List<Row>> ReadAsync(string file, CancellationToken ct)
    {
        await using var stream = typeof(StockSeeder).Assembly.GetManifestResourceStream(ResourcePrefix + file)
            ?? throw new InvalidOperationException($"{file} is missing from the build.");
        return await JsonSerializer.DeserializeAsync<List<Row>>(stream, cancellationToken: ct) ?? new();
    }
}
