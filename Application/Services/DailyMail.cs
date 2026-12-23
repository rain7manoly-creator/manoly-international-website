using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ManolyWarehouse.Domain.Entities;
using ManolyWarehouse.Extensions;
using ManolyWarehouse.Infrastructure.Persistence;

namespace ManolyWarehouse.Application.Services;

/// <summary>
/// Sends email through an SMTP account given as server secrets (never typed in the app):
/// SMTP_USER and SMTP_PASSWORD (for Gmail: the address and an «App password»), optional
/// SMTP_HOST (default smtp.gmail.com), SMTP_PORT (587), MAIL_FROM (default SMTP_USER).
/// </summary>
public class MailSender
{
    private readonly ILogger<MailSender> _log;
    public MailSender(ILogger<MailSender> log) => _log = log;

    private static string? Env(string k) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : null;
    public bool IsConfigured => Env("SMTP_USER") != null && Env("SMTP_PASSWORD") != null;
    public string? FromAddress => Env("MAIL_FROM") ?? Env("SMTP_USER");

    public async Task SendAsync(IEnumerable<string> to, string subject, string html, (string Name, byte[] Bytes)? attachment, CancellationToken ct)
    {
        if (!IsConfigured) throw new InvalidOperationException("البريد غير مفعّل بعد.");
        using var msg = new MailMessage { From = new MailAddress(FromAddress!, "منولي — المستودع"), Subject = subject, Body = html, IsBodyHtml = true,
                                          BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
        foreach (var t in to) msg.To.Add(t);
        if (attachment is { } a) msg.Attachments.Add(new Attachment(new MemoryStream(a.Bytes), a.Name, "application/zip"));
        using var smtp = new SmtpClient(Env("SMTP_HOST") ?? "smtp.gmail.com", int.TryParse(Env("SMTP_PORT"), out var p) ? p : 587)
        {
            EnableSsl = Env("SMTP_SSL") != "false", DeliveryMethod = SmtpDeliveryMethod.Network, UseDefaultCredentials = false,
            Credentials = new NetworkCredential(Env("SMTP_USER"), Env("SMTP_PASSWORD")), Timeout = 60_000
        };
        await smtp.SendMailAsync(msg, ct);
        _log.LogInformation("Mail sent: {Subject} → {Count} recipient(s)", subject, msg.To.Count);
    }
}

/// <summary>Settings for the evening job, kept in the database and changed on the backup page.</summary>
public static class DailySettings
{
    public const string RecipientsKey = "daily.recipients";
    public const string TimeKey = "daily.time";
    public const string LastResultKey = "daily.last";
    public const string DefaultTime = "20:00";

    public static async Task<string?> GetAsync(AppDbContext db, string key, CancellationToken ct) =>
        (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct))?.Value;

    public static async Task SetAsync(AppDbContext db, string key, string? value, CancellationToken ct)
    {
        var s = await db.AppSettings.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (s == null) db.AppSettings.Add(AppSetting.Create(key, value)); else s.Set(value);
        await db.SaveChangesAsync(ct);
    }

    public static List<string> ParseRecipients(string? text) =>
        (text ?? "").Split(new[] { ',', ';', ' ', '\n', '،' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Contains('@') && x.Contains('.')).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
}

/// <summary>
/// Every evening (20:00 warehouse time by default): makes the day's backup and, when email is set up,
/// sends «تقرير اليوم» with the backup attached. Runs once a day even with two servers (the day is claimed in the database).
/// </summary>
public class DailyJob : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<DailyJob> _log;
    public DailyJob(IServiceScopeFactory scopes, ILogger<DailyJob> log) { _scopes = scopes; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(60), stop);   // let the app finish starting
        while (!stop.IsCancellationRequested)
        {
            try { await TickAsync(stop); }
            catch (Exception ex) when (!stop.IsCancellationRequested) { _log.LogError(ex, "Daily job failed"); }
            await Task.Delay(TimeSpan.FromMinutes(5), stop);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow.ToLocal();
        var time = TimeOnly.TryParse(await DailySettings.GetAsync(db, DailySettings.TimeKey, ct) ?? DailySettings.DefaultTime, out var t) ? t : new TimeOnly(20, 0);
        var today = DateOnly.FromDateTime(now);
        // Before today's time: if the server was asleep last evening, send yesterday's report now
        var day = TimeOnly.FromDateTime(now) >= time ? today : today.AddDays(-1);
        if (day != today)
        {
            // only catch up once the daily email has run at least once (not on a fresh install)
            if (!await db.StockImports.AnyAsync(i => i.Name.StartsWith("daily-"), ct)) return;
        }

        // Claim the day (the name is unique, so only one server wins)
        var claim = $"daily-{day:yyyy-MM-dd}";
        if (await db.StockImports.AnyAsync(i => i.Name == claim, ct)) return;
        db.StockImports.Add(StockImport.Create(claim));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return; }   // the other server took it

        if (day != today) _log.LogWarning("Daily report for {Day} was missed (server asleep) — sending it now", day);
        await RunAsync(scope.ServiceProvider, "auto", null, ct, day);
    }

    /// <summary>Backup + email now. Returns a line for the page («تم…» / the problem).</summary>
    public static async Task<string> RunAsync(IServiceProvider sp, string kind, string? by, CancellationToken ct, DateOnly? day = null)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var log = sp.GetRequiredService<ILogger<DailyJob>>();
        var backup = await sp.GetRequiredService<IBackupService>().CreateAsync(kind, by, ct);
        string result;
        var mail = sp.GetRequiredService<MailSender>();
        var to = DailySettings.ParseRecipients(await DailySettings.GetAsync(db, DailySettings.RecipientsKey, ct));
        if (!mail.IsConfigured) result = $"حُفظت النسخة الاحتياطية ({backup.SizeBytes / 1024} KB). البريد غير مفعّل بعد، فلم يُرسل التقرير.";
        else if (to.Count == 0) result = $"حُفظت النسخة الاحتياطية ({backup.SizeBytes / 1024} KB). لا يوجد بريد مستلم، فلم يُرسل التقرير.";
        else
        {
            try
            {
                var report = await sp.GetRequiredService<IReportService>().BuildAsync(day, ct);
                var html = ReportEmail.Render(report);
                var subject = $"تقرير المستودع — {report.Day:yyyy/MM/dd}";
                // Gmail takes up to 25 MB; above ~15 MB send the report without the file (it stays in the app)
                (string, byte[])? att = backup.Content.Length < 15_000_000 ? (backup.FileName, backup.Content) : null;
                await mail.SendAsync(to, subject, html, att, ct);
                result = $"أُرسل التقرير والنسخة الاحتياطية إلى {string.Join("، ", to)}.";
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Daily mail failed");
                result = $"حُفظت النسخة الاحتياطية، لكن تعذّر إرسال البريد: {ex.Message}";
            }
        }
        await DailySettings.SetAsync(db, DailySettings.LastResultKey, $"{DateTime.UtcNow.ToLocal():yyyy/MM/dd HH:mm} — {result}", ct);
        return result;
    }
}

/// <summary>«تقرير اليوم» as an email (inline styles only, right-to-left).</summary>
public static class ReportEmail
{
    public const string AppUrl = "https://manoly-warehouse.fly.dev";

    public static string Render(DayReport r)
    {
        static string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        static string N(decimal v) => v.ToString("#,0.###");
        static string S(decimal v) => (v > 0 ? "+" : "") + v.ToString("#,0.###");
        var sb = new StringBuilder();
        sb.Append("<div dir='rtl' style='font-family:Tahoma,Arial,sans-serif;color:#111;max-width:640px;margin:0 auto'>");
        sb.Append("<div style='border-top:4px solid #CA292E;padding:14px 0 4px'><b style='font-size:20px'>تقرير المستودع</b>");
        sb.Append($"<div style='color:#58595B;font-size:13px'>{r.Day:yyyy/MM/dd}</div></div>");

        void Kpi(string label, string value, bool red = false) =>
            sb.Append($"<td style='padding:10px;border:1px solid #E3E4E5;border-radius:8px;text-align:center'><div style='font-size:22px;font-weight:bold;color:{(red ? "#CA292E" : "#111")}'>{value}</div><div style='font-size:12px;color:#58595B'>{label}</div></td>");
        sb.Append("<table cellspacing='6' style='width:100%;margin:8px 0'><tr>");
        Kpi("نفد الآن — المستودع", r.MainOutNow.ToString(), true);
        Kpi("ناقص — الخشب", r.WoodLowNow.ToString(), true);
        Kpi("حركات المستودع", r.MainEvents.Count.ToString());
        Kpi("حركات الخشب", r.WoodEvents.Count.ToString());
        sb.Append("</tr></table>");

        var warn = r.MainLines.Where(l => l.Warn).Select(l => (l, "المستودع")).Concat(r.WoodLines.Where(l => l.Warn).Select(l => (l, "الخشب"))).ToList();
        if (warn.Any())
        {
            sb.Append("<h3 style='color:#CA292E;margin:18px 0 6px'>⚠ نفد أو وصل لرقم التنبيه اليوم</h3><table style='width:100%;border-collapse:collapse'>");
            foreach (var (l, where) in warn)
                sb.Append($"<tr><td style='padding:6px;border-bottom:1px solid #F5D5D6'>{E(l.Name)} <span style='color:#A7A9AC;font-size:12px'>· {where} · {E(l.Group)}</span></td><td style='padding:6px;border-bottom:1px solid #F5D5D6;color:#CA292E;font-weight:bold;text-align:left'>{N(l.After)}</td></tr>");
            sb.Append("</table>");
        }

        void Lines(string title, List<ReportLine> lines)
        {
            sb.Append($"<h3 style='margin:18px 0 6px'>{title}</h3>");
            if (!lines.Any()) { sb.Append("<div style='color:#58595B;font-size:13px'>لا تغيير اليوم.</div>"); return; }
            sb.Append("<table style='width:100%;border-collapse:collapse;font-size:13px'>");
            foreach (var l in lines.Take(60))
                sb.Append($"<tr><td style='padding:5px;border-bottom:1px solid #F1F1F2'>{E(l.Name)}<div style='color:#A7A9AC;font-size:11px'>{E(l.Group)} · من {N(l.Before)} إلى {N(l.After)} {E(l.Unit)}</div></td><td style='padding:5px;border-bottom:1px solid #F1F1F2;font-weight:bold;text-align:left;color:{(l.Net < 0 ? "#CA292E" : "#2F7A4A")}'><span dir='ltr'>{S(l.Net)}</span></td></tr>");
            if (lines.Count > 60) sb.Append($"<tr><td colspan='2' style='padding:5px;color:#58595B'>و {lines.Count - 60} صنف آخر — التفاصيل في التطبيق.</td></tr>");
            sb.Append("</table>");
        }
        Lines("المستودع — تغيّر المخزون", r.MainLines);
        Lines("مستودع الخشب — تغيّر الكميات", r.WoodLines);

        sb.Append($"<p style='margin:20px 0'><a href='{AppUrl}/report?d={r.Day:yyyy-MM-dd}' style='background:#CA292E;color:#fff;padding:10px 16px;border-radius:8px;text-decoration:none'>فتح التقرير الكامل في التطبيق</a></p>");
        sb.Append("<p style='color:#A7A9AC;font-size:11px'>النسخة الاحتياطية لهذا اليوم مرفقة (ملف zip فيه Excel). تُحفظ أيضاً آخر 30 نسخة داخل التطبيق.</p></div>");
        return sb.ToString();
    }
}
