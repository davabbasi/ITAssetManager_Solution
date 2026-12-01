using System.Security.Claims;
using System.Security.Cryptography.Xml;
using ITAssetManager.Data;
using ITAssetManager.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.CodeAnalysis;
using Microsoft.EntityFrameworkCore;

namespace ITAssetManager.Pages.Assets;

[Authorize(Policy = "RequireITRole")]
public class DetailsModel : PageModel
{
    private readonly ApplicationDbContext _context;
    public DetailsModel(ApplicationDbContext context) => _context = context;
    public AssemblyComponent? InstalledIn { get; set; }
    public Asset Asset { get; set; } = null!;
    public List<AssetAssignment> Assignments { get; set; } = new();
    [BindProperty] public AssetAssignment Assignment { get; set; } = new();
    public WarehouseTransfer Transfer { get; set; } = new();
    public WarehouseTransferItem TransferItem { get; set; } = new();
    public List<MaintenanceLog> MaintenanceLogs { get; set; } = new();
    public List<AssemblyComponent> InstalledList { get; set; }
    public List<AssemblyComponent> ActiveComponents { get; set; } = new();

    public async Task<IActionResult> OnGetAsync(int id)
    {
        var asset = await _context.Assets
            .Include(a => a.Category)
            .Include(a => a.SpecValues)
            .ThenInclude(sv => sv.Specification)
            .Include(a => a.SpecValues)
            .ThenInclude(sv => sv.SpecValue)
            .Include(a=>a.Components)
            .ThenInclude(a=>a.ComponentAsset)
            .FirstOrDefaultAsync(a => a.Id == id);

        if (asset == null) return NotFound();
        Asset = asset;

        var components = await _context.AssemblyComponents
           .Include(c => c.ComponentAsset)
               .ThenInclude(a => a!.Category)
           .Where(c => c.PcAssetId == id)
           .OrderBy(c => c.Id)
           .ToListAsync();

        ActiveComponents = components.Where(c => c.RemovedAt == null).ToList();


        InstalledIn = await _context.AssemblyComponents
            .Include(x => x.PcAsset).OrderByDescending(x => x.InstalledAt)
            .FirstOrDefaultAsync(x =>
            x.ComponentAssetId == Asset.Id &&
            x.RemovedAt == null);

        InstalledList = await _context.AssemblyComponents
            .Include(x => x.PcAsset)
            .Where(x => x.ComponentAssetId == Asset.Id)
           .ToListAsync();


        Assignments = await _context.AssetAssignments
            .Where(a => a.AssetId == id)
            .OrderByDescending(a => a.AssignedAt)
            .ToListAsync();

        MaintenanceLogs = await _context.MaintenanceLogs
            .Where(m => m.AssetId == id)
            .OrderByDescending(m => m.StartDate)
            .ToListAsync();


        return Page();
    }

    public async Task<IActionResult> OnPostScrapAsync(int id)
    {
        var now = DateTime.Now;
        var currentUser = User.Identity?.Name ?? "سیستم";

        // 1. دریافت تجهیز و تجهیزات داخلی آن
        var asset = await _context.Assets
            .Include(a => a.Components)
            .FirstOrDefaultAsync(a => a.Id == id);

        if (asset == null)
            return NotFound();

        // 2. بررسی وضعیت مجاز برای اسقاط
        if (asset.Status != AssetStatus.Assigned &&
            asset.Status != AssetStatus.InStorage)
        {
            TempData["AssetScrapError"] =
                "فقط تجهیزات تخصیص‌یافته به کارمند یا موجود در انبار قابلیت اسقاط دارند.";

            return RedirectToPage(new { id });
        }

        // 3. بررسی وجود تجهیزات داخلی فعال
        if (asset.Components.Any(x => x.RemovedAt == null))
        {
            TempData["AssetScrapError"] =
                "به علت وجود تجهیزات داخلی امکان اسقاط وجود ندارد. ابتدا تجهیزات داخلی را خارج کنید.";

            return RedirectToPage(new { id });
        }

        if (!asset.ProductId.HasValue)
        {
            TempData["AssetScrapError"] =
                "کالای مرتبط با این تجهیز مشخص نشده است.";

            return RedirectToPage(new { id });
        }

        await using var transaction =await _context.Database.BeginTransactionAsync();

        try
        {
            // 4. پیدا کردن انبار اصلی تجهیز
            var assetWarehouse = await _context.Warehouses
                .FirstOrDefaultAsync(w => w.Id == asset.WarehouseId);

            if (assetWarehouse == null ||
                assetWarehouse.Type != WarehouseType.Asset)
            {
                throw new Exception(
                    "انبار اصلی تجهیز معتبر نیست یا از نوع انبار تجهیزات نیست.");
            }

            // 5. پیدا کردن انبار اسقاط
            var scrapWarehouse = await _context.Warehouses
                .FirstOrDefaultAsync(w => w.Type == WarehouseType.Scrap);

            if (scrapWarehouse == null)
            {
                throw new Exception("انبار اسقاط در سیستم تعریف نشده است.");
            }

            if (assetWarehouse.Id == scrapWarehouse.Id)
            {
                throw new Exception(
                    "انبار تجهیزات و انبار اسقاط نمی‌توانند یکسان باشند.");
            }

            // 6. اگر تجهیز در انبار است، موجودی انبار تجهیزات را کاهش بده
            if (asset.Status == AssetStatus.InStorage)
            {
                var affectedStock = await _context.WarehouseStocks
                    .Where(s =>
                        s.WarehouseId == assetWarehouse.Id &&
                        s.ProductId == asset.ProductId.Value &&
                        s.Quantity >= 1)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(s => s.Quantity, s => s.Quantity - 1)
                        .SetProperty(s => s.UpdatedAt, now));

                if (affectedStock == 0)
                {
                    throw new Exception(
                        "موجودی کالای مربوط به این تجهیز در انبار تجهیزات کافی نیست.");
                }
            }

            // 7. افزایش موجودی انبار اسقاط
            var affectedScrapStock = await _context.WarehouseStocks
                .Where(s =>
                    s.WarehouseId == scrapWarehouse.Id &&
                    s.ProductId == asset.ProductId.Value)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.Quantity, s => s.Quantity + 1)
                    .SetProperty(s => s.UpdatedAt, now));

            if (affectedScrapStock == 0)
            {
                _context.WarehouseStocks.Add(new WarehouseStock
                {
                    WarehouseId = scrapWarehouse.Id,
                    ProductId = asset.ProductId.Value,
                    Quantity = 1,
                    UpdatedAt = now
                });
            }

            // 8. اگر تجهیز از انبار اسقاط می‌شود، سند انتقال ایجاد کن
            WarehouseTransferItem? transferItem = null;

            if (asset.Status == AssetStatus.InStorage)
            {
                var transfer = new WarehouseTransfer
                {
                    SourceWarehouseId = assetWarehouse.Id,
                    DestinationWarehouseId = scrapWarehouse.Id,
                    TransferDate = now,

                    TransferNumber = (await _context.WarehouseTransfers
                        .Select(x => (int?)x.TransferNumber)
                        .MaxAsync() ?? 0) + 1,

                    Status = DocumentStatus.Posted,
                    Description = $"انتقال جهت اسقاط تجهیز «{asset.Name}»",
                    CreatedBy = currentUser,
                    CreatedAt = now,
                    TransferSource = TransferSource.Scrap
                };

                _context.WarehouseTransfers.Add(transfer);

                transferItem = new WarehouseTransferItem
                {
                    WarehouseTransfer = transfer,
                    RowNumber = 1,
                    ProductId = asset.ProductId.Value,
                    Quantity = 1,
                    Description = $"اسقاط تجهیز «{asset.Name}»"
                };

                _context.WarehouseTransferItems.Add(transferItem);

                // ذخیره برای دریافت شناسه قلم انتقال
                await _context.SaveChangesAsync();

                // تراکنش خروج از انبار تجهیزات
                _context.InventoryTransactions.Add(new InventoryTransaction
                {
                    WarehouseId = assetWarehouse.Id,
                    ProductId = asset.ProductId.Value,
                    AssetId = asset.Id,
                    Quantity = -1,
                    Type = InventoryTransactionType.TransferOut,
                    TransactionDate = now,
                    TransferItemId = transferItem.Id,
                    Description = $"خروج جهت اسقاط تجهیز «{asset.Name}»",
                    CreatedAt = now,
                    CreatedBy = currentUser
                });

                // تراکنش ورود به انبار اسقاط
                _context.InventoryTransactions.Add(new InventoryTransaction
                {
                    WarehouseId = scrapWarehouse.Id,
                    ProductId = asset.ProductId.Value,
                    AssetId = asset.Id,
                    Quantity = 1,
                    Type = InventoryTransactionType.TransferIn,
                    TransactionDate = now,
                    TransferItemId = transferItem.Id,
                    Description = $"ورود به انبار اسقاط تجهیز «{asset.Name}»",
                    CreatedAt = now,
                    CreatedBy = currentUser
                });
            }
            else
            {
                // 9. تجهیز در اختیار کارمند است؛ مستقیماً وارد انبار اسقاط می‌شود
                _context.InventoryTransactions.Add(new InventoryTransaction
                {
                    WarehouseId = scrapWarehouse.Id,
                    ProductId = asset.ProductId.Value,
                    AssetId = asset.Id,
                    Quantity = 1,
                    Type = InventoryTransactionType.ScrapIn,
                    TransactionDate = now,
                    Description = $"اسقاط مستقیم تجهیز «{asset.Name}» از نزد کارمند",
                    CreatedAt = now,
                    CreatedBy = currentUser
                });
            }

            // 10. تغییر وضعیت تجهیز به صورت شرطی
            var affectedAsset = await _context.Assets
                .Where(a =>
                    a.Id == asset.Id &&
                    (a.Status == AssetStatus.Assigned ||
                     a.Status == AssetStatus.InStorage))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(a => a.Status, AssetStatus.Scrapped)
                    .SetProperty(a => a.StatusNote, "تجهیز اسقاط شده است.")
                    .SetProperty(a => a.WarehouseId, scrapWarehouse.Id)
                    .SetProperty(a => a.EmployeeId, (int?)null)
                    .SetProperty(a => a.EmployeeName, (string?)null)
                    .SetProperty(a => a.DepartmentId, (int?)null)
                    .SetProperty(a => a.DepartmentName, (string?)null)
                    .SetProperty(a => a.Location, scrapWarehouse.WarehouseName)
                    .SetProperty(a => a.UpdatedAt, now));

            if (affectedAsset == 0)
            {
                throw new Exception(
                    "وضعیت تجهیز تغییر کرده است. لطفاً صفحه را مجدداً بارگذاری کنید.");
            }

            // 11. ذخیره نهایی
            await _context.SaveChangesAsync();

            // 12. تأیید تراکنش
            await transaction.CommitAsync();

            TempData["AssetScrapSuccess"] =
                "تجهیز با موفقیت اسقاط و به انبار اسقاط منتقل شد.";

            return RedirectToPage(new { id });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();

            TempData["AssetScrapError"] =
                $"در هنگام اسقاط تجهیز خطایی رخ داد: {ex.Message}";

            return RedirectToPage(new { id });
        }
    }

    public async Task<IActionResult> OnPostReturnAsync(int id)
    {
        var now = DateTime.Now;
        var currentUser = User.Identity?.Name ?? "سیستم";

        // 1. دریافت تجهیز
        var asset = await _context.Assets
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == id);

        if (asset == null)
            return NotFound();

        // 2. بررسی وضعیت تجهیز
        if (asset.Status != AssetStatus.Assigned)
        {
            TempData["AssetReturnError"] =
                "فقط تجهیزاتی که در اختیار کارمند هستند قابلیت برگشت به انبار را دارند.";

            return RedirectToPage(new { id });
        }

        if (!asset.ProductId.HasValue)
        {
            TempData["AssetReturnError"] =
                "کالای مرتبط با این تجهیز مشخص نشده است.";

            return RedirectToPage(new { id });
        }

        await using var transaction =
            await _context.Database.BeginTransactionAsync();

        try
        {
            // 3. پیدا کردن انبار اصلی تجهیز
            var assetWarehouse = await _context.Warehouses
                .FirstOrDefaultAsync(w => w.Id == asset.WarehouseId);

            if (assetWarehouse == null ||
                assetWarehouse.Type != WarehouseType.Asset)
            {
                throw new Exception(
                    "انبار اصلی این تجهیز معتبر نیست یا از نوع انبار تجهیزات نیست.");
            }

            // 4. افزایش موجودی انبار
            var affectedStock = await _context.WarehouseStocks
                .Where(s =>
                    s.WarehouseId == assetWarehouse.Id &&
                    s.ProductId == asset.ProductId.Value)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.Quantity, s => s.Quantity + 1)
                    .SetProperty(s => s.UpdatedAt, now));

            // اگر رکورد موجودی وجود نداشت، ایجاد می‌کنیم
            if (affectedStock == 0)
            {
                _context.WarehouseStocks.Add(new WarehouseStock
                {
                    WarehouseId = assetWarehouse.Id,
                    ProductId = asset.ProductId.Value,
                    Quantity = 1,
                    UpdatedAt = now
                });
            }

            // 5. ثبت تاریخچه برگشت تجهیز
            var assignment = new AssetAssignment
            {
                AssetId = asset.Id,

                FromEmployeeId = asset.EmployeeId,
                FromEmployeeName = asset.EmployeeName,
                FromDepartmentId = asset.DepartmentId,
                FromDepartmentName = asset.DepartmentName,
                FromLocation = asset.Location,

                ToEmployeeId = null,
                ToEmployeeName = null,
                ToDepartmentId = null,
                ToDepartmentName = null,
                ToLocation = assetWarehouse.WarehouseName,

                AssignedAt = now,
                AssignedBy = currentUser,
                Reason = "برگشت تجهیز از کارمند به انبار"
            };

            _context.AssetAssignments.Add(assignment);

            // 6. ثبت تراکنش ورود به انبار
            _context.InventoryTransactions.Add(new InventoryTransaction
            {
                WarehouseId = assetWarehouse.Id,
                ProductId = asset.ProductId.Value,
                AssetId = asset.Id,
                Quantity = 1,
                Type = InventoryTransactionType.ReturnFromEmployee,
                TransactionDate = now,
                Description = $"برگشت تجهیز «{asset.Name}» از کارمند به انبار",
                CreatedAt = now,
                CreatedBy = currentUser
            });

            // 7. تغییر وضعیت تجهیز
            // فقط اگر تجهیز هنوز Assigned باشد، تغییر انجام می‌شود.
            var affectedAsset = await _context.Assets
                .Where(a =>
                    a.Id == asset.Id &&
                    a.Status == AssetStatus.Assigned)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(a => a.Status, AssetStatus.InStorage)
                    .SetProperty(a => a.StatusNote, "تجهیز به انبار برگشت داده شده است.")
                    .SetProperty(a => a.EmployeeId, (int?)null)
                    .SetProperty(a => a.EmployeeName, (string?)null)
                    .SetProperty(a => a.DepartmentId, (int?)null)
                    .SetProperty(a => a.DepartmentName, (string?)null)
                    .SetProperty(a => a.Location, assetWarehouse.WarehouseName)
                    .SetProperty(a => a.UpdatedAt, now));

            if (affectedAsset == 0)
            {
                throw new Exception(
                    "وضعیت تجهیز تغییر کرده است. احتمالاً این تجهیز قبلاً برگشت داده شده است.");
            }

            // 8. ذخیره تغییرات
            await _context.SaveChangesAsync();

            // 9. تأیید تراکنش
            await transaction.CommitAsync();

            TempData["AssetReturnSuccess"] =
                "تجهیز با موفقیت به انبار تجهیزات برگشت داده شد.";

            return RedirectToPage(new { id });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();

            TempData["AssetReturnError"] =
                $"در هنگام برگشت تجهیز خطایی رخ داد: {ex.Message}";

            return RedirectToPage(new { id });
        }
    }

}
