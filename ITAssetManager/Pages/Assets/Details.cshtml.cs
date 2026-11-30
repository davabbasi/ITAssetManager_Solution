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
        // 1. پیدا کردن تجهیز
        var asset = await _context.Assets
            .Include(a => a.Components)
            .FirstOrDefaultAsync(a => a.Id == id);

        if (asset == null)
            return NotFound();

        // 2. بررسی وضعیت تجهیز
        if (asset.Status == AssetStatus.Faulty ||
            asset.Status == AssetStatus.Scrapped ||
            asset.Status == AssetStatus.Waste)
        {
            TempData["AssetScrapError"] =
                "فقط تجهیزات فعال قابلیت اسقاط شدن را دارند.";

            return RedirectToPage(new { id });
        }

        // 3. بررسی وجود تجهیزات داخلی
        if (asset.Components.Any(x => x.RemovedAt == null))
        {
            TempData["AssetScrapError"] =
                "به علت وجود تجهیزات داخلی امکان اسقاط وجود ندارد. ابتدا تجهیزات داخلی را خارج کنید.";

            return RedirectToPage(new { id });
        }

        await using var transaction =
            await _context.Database.BeginTransactionAsync();

        try
        {
            // 4. پیدا کردن انبار تجهیزات
            var assetWarehouse = await _context.Warehouses
                .FirstOrDefaultAsync(w => w.Type == WarehouseType.Asset);

            if (assetWarehouse == null)
            {
                throw new Exception("انبار تجهیزات در سیستم تعریف نشده است.");
            }

            // 5. پیدا کردن انبار اسقاط
            var scrapWarehouse = await _context.Warehouses
                .FirstOrDefaultAsync(w => w.Type == WarehouseType.Scrap);

            if (scrapWarehouse == null)
            {
                throw new Exception("انبار اسقاط در سیستم تعریف نشده است.");
            }

            // 6. بررسی اینکه انبار مبدأ و مقصد یکی نباشند
            if (assetWarehouse.Id == scrapWarehouse.Id)
            {
                throw new Exception("انبار تجهیزات و انبار اسقاط نمی‌توانند یکسان باشند.");
            }

            // 7. بررسی موجودی تجهیز در انبار تجهیزات
            var stock = await _context.WarehouseStocks
                .FirstOrDefaultAsync(x =>
                    x.WarehouseId == assetWarehouse.Id &&
                    x.ProductId == asset.ProductId);

            if (stock == null || stock.Quantity < 1)
            {
                throw new Exception(
                    "موجودی کالای مربوط به این تجهیز در انبار تجهیزات کافی نیست.");
            }

            // 8. ایجاد سند انتقال مستقیم به انبار اسقاط
            var transfer = new WarehouseTransfer
            {
                SourceWarehouseId = assetWarehouse.Id,
                DestinationWarehouseId = scrapWarehouse.Id,
                TransferDate = DateTime.Now,

                TransferNumber = (await _context.WarehouseTransfers
                    .Select(x => (int?)x.TransferNumber)
                    .MaxAsync() ?? 0) + 1,

                Status = DocumentStatus.Posted,
                Description = $"انتقال مستقیم جهت اسقاط تجهیز «{asset.Name}»",
                CreatedBy = User.Identity?.Name ?? "سیستم",
                CreatedAt = DateTime.Now,
                TransferSource = TransferSource.Scrap
            };

            _context.WarehouseTransfers.Add(transfer);

            // 9. ایجاد قلم انتقال
            var transferItem = new WarehouseTransferItem
            {
                WarehouseTransfer = transfer,
                RowNumber = 1,
                ProductId = (int)asset.ProductId,
                Quantity = 1,
                Description = $"اسقاط تجهیز «{asset.Name}»"
            };

            _context.WarehouseTransferItems.Add(transferItem);

            // 10. کاهش موجودی انبار تجهیزات
            stock.Quantity -= 1;
            stock.UpdatedAt = DateTime.Now;

            // 11. افزایش موجودی انبار اسقاط
            var scrapStock = await _context.WarehouseStocks
                .FirstOrDefaultAsync(x =>
                    x.WarehouseId == scrapWarehouse.Id &&
                    x.ProductId == asset.ProductId);

            if (scrapStock == null)
            {
                scrapStock = new WarehouseStock
                {
                    WarehouseId = scrapWarehouse.Id,
                    ProductId = (int)asset.ProductId,
                    Quantity = 1,
                    UpdatedAt = DateTime.Now
                };

                _context.WarehouseStocks.Add(scrapStock);
            }
            else
            {
                scrapStock.Quantity += 1;
                scrapStock.UpdatedAt = DateTime.Now;
            }

            // 12. ذخیره سند انتقال و قلم آن
            await _context.SaveChangesAsync();

            // 13. ثبت تراکنش خروج از انبار تجهیزات
            _context.InventoryTransactions.Add(new InventoryTransaction
            {
                WarehouseId = assetWarehouse.Id,
                ProductId = (int)asset.ProductId,
                Quantity = -1,
                Type = InventoryTransactionType.TransferOut,
                TransactionDate = DateTime.Now,
                TransferItemId = transferItem.Id,
                Description = $"انتقال جهت اسقاط تجهیز «{asset.Name}»",
                CreatedAt = DateTime.Now,
                CreatedBy = User.Identity?.Name ?? "سیستم"
            });

            // 14. ثبت تراکنش ورود به انبار اسقاط
            _context.InventoryTransactions.Add(new InventoryTransaction
            {
                WarehouseId = scrapWarehouse.Id,
                ProductId = (int)asset.ProductId,
                Quantity = 1,
                Type = InventoryTransactionType.TransferIn,
                TransactionDate = DateTime.Now,
                TransferItemId = transferItem.Id,
                Description = $"ورود به انبار اسقاط تجهیز «{asset.Name}»",
                CreatedAt = DateTime.Now,
                CreatedBy = User.Identity?.Name ?? "سیستم"
            });

            // 15. تغییر وضعیت تجهیز
            asset.Status = AssetStatus.Scrapped;
            asset.StatusNote = "تجهیز اسقاط شده است.";

            // 16. تغییر انبار تجهیز به انبار اسقاط
            asset.WarehouseId = scrapWarehouse.Id;

            // 17. پاک کردن اطلاعات مسئول و محل قبلی
            asset.EmployeeId = null;
            asset.EmployeeName = null;
            asset.DepartmentId = null;
            asset.DepartmentName = null;

            asset.Location = scrapWarehouse.WarehouseName;
            asset.UpdatedAt = DateTime.Now;

            // 18. ذخیره نهایی
            await _context.SaveChangesAsync();

            // 19. تأیید تراکنش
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
}
