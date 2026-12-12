using System.Globalization;
using System.Security.Cryptography;
using HanyOptics.BusinessLogic.Interfaces;
using HanyOptics.BusinessLogic.Models;
using HanyOptics.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace HanyOptics.Web.Controllers;

// طلبية العدسات: what is waiting to be sent to the lens companies, company by company. The
// staff download an Excel file per company, send it themselves (WhatsApp, e-mail), and then
// press «تم الإرسال». The system never talks to the companies.
//
// «تم الإرسال» is only valid for a file this server actually made: the download hands back a
// signed, time-limited receipt that carries the exact lines (and the fingerprints they had),
// and the button posts nothing but that receipt. So what gets recorded as sent is what was in
// the file, however the page has changed since.
[Authorize]
public class LensOrdersController : Controller
{
    private const string ReceiptHeader = "X-Lens-Receipt";
    private static readonly TimeSpan ReceiptLifetime = TimeSpan.FromMinutes(30);

    private readonly ILensOrderService _lensOrders;
    private readonly ICurrentUser _currentUser;
    private readonly ITimeLimitedDataProtector _receipts;
    private readonly ILogger<LensOrdersController> _logger;

    public LensOrdersController(ILensOrderService lensOrders, ICurrentUser currentUser, IDataProtectionProvider protection, ILogger<LensOrdersController> logger)
    {
        _lensOrders = lensOrders;
        _currentUser = currentUser;
        _receipts = protection.CreateProtector("HanyOptics.LensOrders.SentReceipt.v1").ToTimeLimitedDataProtector();
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        // Versions inside the lines are read before the lines themselves (GetPendingAsync).
        ViewBag.Companies = await _lensOrders.GetCompaniesAsync();
        return View(await _lensOrders.GetPendingAsync());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeCompany(int orderId, int itemId, string? version, int supplierId)
    {
        var outcome = await _lensOrders.ChangeCompanyAsync(orderId, itemId, version, supplierId);
        Report(outcome, "تم نقل السطر للشركة الجديدة");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(int orderId, int itemId, string? version, int lineId, string? reason)
    {
        var outcome = await _lensOrders.RemoveLineAsync(orderId, itemId, version, lineId, reason);
        Report(outcome, "تمت إزالة السطر من الطلبية");
        return RedirectToAction(nameof(Index));
    }

    // Makes the file. Writes nothing to the database. Refused with a plain-text 409 when any
    // line is no longer what the page showed; otherwise the file comes back together with the
    // receipt «تم الإرسال» will need.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Download(int supplierId, string[]? tokens)
    {
        var outcome = await _lensOrders.PrepareExportAsync(supplierId, tokens ?? []);
        if (!outcome.Succeeded)
            return new ContentResult { StatusCode = StatusCodes.Status409Conflict, ContentType = "text/plain; charset=utf-8", Content = outcome.ErrorMessage };

        byte[] file;
        try
        {
            file = LensOrderExcel.Build(outcome.SupplierName, outcome.Lines);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Building the lens order file failed. SupplierId={SupplierId}", supplierId);
            return new ContentResult { StatusCode = StatusCodes.Status500InternalServerError, ContentType = "text/plain; charset=utf-8", Content = "تعذر عمل الملف — حاول مرة أخرى" };
        }

        var receipt = _receipts.Protect(string.Join('|', _currentUser.RequireUserId(), supplierId, string.Join(',', tokens!)), ReceiptLifetime);
        Response.Headers[ReceiptHeader] = receipt;

        return File(file, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", LensOrderExcel.FileName(outcome.SupplierName));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkSent(string? receipt)
    {
        string payload;
        try
        {
            payload = _receipts.Unprotect(receipt ?? string.Empty);
        }
        catch (CryptographicException)
        {
            TempData["LensOrderError"] = "إيصال الملف انتهت صلاحيته أو غير صحيح. نزّل الملف من جديد قبل «تم الإرسال».";
            return RedirectToAction(nameof(Index));
        }

        // user id | supplier | tokens - the receipt belongs to whoever downloaded the file.
        var parts = payload.Split('|', 3);
        if (parts.Length != 3 || parts[0] != _currentUser.RequireUserId().ToString(CultureInfo.InvariantCulture) || !int.TryParse(parts[1], out var supplierId))
        {
            TempData["LensOrderError"] = "إيصال الملف غير صحيح. نزّل الملف من جديد.";
            return RedirectToAction(nameof(Index));
        }

        var outcome = await _lensOrders.MarkSentAsync(supplierId, parts[2].Split(','));
        Report(outcome, "تم تسجيل الإرسال");
        return RedirectToAction(nameof(Index));
    }

    private void Report(OperationResult outcome, string success)
    {
        if (outcome.Succeeded)
            TempData["LensOrderMessage"] = success;
        else
            TempData["LensOrderError"] = outcome.ErrorMessage ?? "تعذر تنفيذ العملية";
    }
}
