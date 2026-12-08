using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using ManolyWarehouse.Application.Services;
using ManolyWarehouse.Infrastructure.Persistence;

namespace ManolyWarehouse.Controllers;

/// <summary>Backups (made every evening, or now) and who gets the evening report by email.</summary>
[Authorize(Policy = "AdminOnly")]
[Route("backup")]
public class BackupController : Controller
{
    private readonly IBackupService _backups;
    private readonly AppDbContext _db;
    private readonly MailSender _mail;
    private readonly IConfiguration _config;
    public BackupController(IBackupService backups, AppDbContext db, MailSender mail, IConfiguration config) { _backups = backups; _db = db; _mail = mail; _config = config; }

    /// <summary>Only the owner account (Seed:AdminUserName, "admin" by default) may use this page — not every admin.</summary>
    public static bool IsOwner(System.Security.Claims.ClaimsPrincipal user, IConfiguration config) =>
        string.Equals(user.Identity?.Name, config["Seed:AdminUserName"] ?? "admin", StringComparison.OrdinalIgnoreCase);

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!IsOwner(User, _config)) context.Result = Forbid();
        base.OnActionExecuting(context);
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Recipients = await DailySettings.GetAsync(_db, DailySettings.RecipientsKey, ct) ?? "";
        ViewBag.Time = await DailySettings.GetAsync(_db, DailySettings.TimeKey, ct) ?? DailySettings.DefaultTime;
        ViewBag.Last = await DailySettings.GetAsync(_db, DailySettings.LastResultKey, ct);
        ViewBag.MailOn = _mail.IsConfigured;
        ViewBag.From = _mail.FromAddress;
        return View(await _backups.ListAsync(ct));
    }

    /// <summary>Make a backup now (and send the report now, when email is set up and send=true).</summary>
    [HttpPost("now")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Now(bool send, CancellationToken ct)
    {
        if (send)
            TempData["SuccessMessage"] = await DailyJob.RunAsync(HttpContext.RequestServices, "manual", User.Identity?.Name, ct);
        else
        {
            var b = await _backups.CreateAsync("manual", User.Identity?.Name, ct);
            TempData["SuccessMessage"] = $"تم عمل نسخة احتياطية ({b.SizeBytes / 1024} KB).";
        }
        return Redirect("/backup");
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Download(int id, CancellationToken ct)
    {
        var b = await _backups.GetAsync(id, ct);
        return b == null ? NotFound() : File(b.Content, "application/zip", b.FileName);
    }

    [HttpPost("settings")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(string? recipients, string? time, CancellationToken ct)
    {
        var list = DailySettings.ParseRecipients(recipients);
        await DailySettings.SetAsync(_db, DailySettings.RecipientsKey, string.Join(", ", list), ct);
        if (TimeOnly.TryParse(time, out var t)) await DailySettings.SetAsync(_db, DailySettings.TimeKey, t.ToString("HH:mm"), ct);
        TempData["SuccessMessage"] = list.Count == 0 ? "تم الحفظ — لا يوجد بريد مستلم." : $"تم الحفظ: سيصل التقرير إلى {string.Join("، ", list)}.";
        return Redirect("/backup");
    }
}
