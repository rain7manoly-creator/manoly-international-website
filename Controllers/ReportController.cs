using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ManolyWarehouse.Application.Services;

namespace ManolyWarehouse.Controllers;

/// <summary>«تقرير اليوم»: the day's moves in the main warehouse and the wood warehouse, and the warnings that matter.</summary>
[Authorize(Policy = "AuthenticatedUser")]
[Route("report")]
public class ReportController : Controller
{
    private readonly IReportService _report;
    public ReportController(IReportService report) => _report = report;

    [HttpGet("")]
    public async Task<IActionResult> Index(string? d, CancellationToken ct) =>
        View(await _report.BuildAsync(DateOnly.TryParse(d, out var day) ? day : null, ct));
}
