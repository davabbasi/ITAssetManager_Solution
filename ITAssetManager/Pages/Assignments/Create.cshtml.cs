using ITAssetManager.Data;
using ITAssetManager.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace ITAssetManager.Pages.Assignments;

[Authorize(Policy = "RequireITRole")]
public class CreateModel : PageModel
{
    private readonly ApplicationDbContext _context;
    public CreateModel(ApplicationDbContext context) => _context = context;

    [BindProperty] public AssetAssignment Assignment { get; set; } = new();
    public Asset? Asset { get; set; }
    public SelectList AssetList { get; set; } = null!;
    public SelectList EmployeeList { get; set; } = null!;
    public SelectList DepartmentList { get; set; } = null!;

    public async Task OnGetAsync(int? assetId)
    {
        if (assetId.HasValue)
        {
            Asset = await _context.Assets

                .FirstOrDefaultAsync(a => a.Id == assetId);

            if (Asset != null)
            {
                Assignment.AssetId = Asset.Id;
                Assignment.FromEmployeeId = Asset.EmployeeId;
                Assignment.FromDepartmentId = Asset.DepartmentId;
                Assignment.FromLocation = Asset.Location;
            }
        }
        await LoadSelectListsAsync();
    }


    public async Task<IActionResult> OnPostAsync()
    {
        ModelState.Remove("Assignment.Asset");
        ModelState.Remove("Assignment.FromEmployee");
        ModelState.Remove("Assignment.ToEmployee");
        ModelState.Remove("Assignment.FromDepartment");
        ModelState.Remove("Assignment.ToDepartment");

        if (!ModelState.IsValid)
        {
            if (Assignment.AssetId > 0)
            {
                Asset = await _context.Assets
                    .FirstOrDefaultAsync(a => a.Id == Assignment.AssetId);
            }

            await LoadSelectListsAsync();
            return Page();
        }

        using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            // 1. دریافت تجهیز از دیتابیس
            var asset = await _context.Assets
                .FirstOrDefaultAsync(a =>
                a.Id == Assignment.AssetId &&
                a.Status == AssetStatus.InStorage);

            if (asset == null)
            {
                throw new Exception(
                    "تجهیز موردنظر پیدا نشد یا قبلاً از انبار تحویل داده شده است.");
            }

            // 2. بررسی وضعیت تجهیز
            if (asset.Status != AssetStatus.InStorage)
            {
                throw new Exception(
                    "فقط تجهیزاتی که در انبار تجهیزات هستند قابل تحویل می‌باشند.");
            }

            if (!asset.ProductId.HasValue)
            {
                throw new Exception("برای این تجهیز کالایی ثبت نشده است.");
            }

            // 3. دریافت انبار متعلق به تجهیز
            var assetWarehouse = await _context.Warehouses
                .FirstOrDefaultAsync(w => w.Id == asset.WarehouseId);

            if (assetWarehouse == null)
            {
                throw new Exception("انبار متعلق به این تجهیز پیدا نشد.");
            }

            if (assetWarehouse.Type != WarehouseType.Asset)
            {
                throw new Exception("انبار متعلق به تجهیز، از نوع انبار تجهیزات نیست.");
            }

            // 4. کنترل موجودی انبار
            var affectedRows = await _context.WarehouseStocks
                .Where(x =>
                x.WarehouseId == assetWarehouse.Id &&
                x.ProductId == asset.ProductId.Value &&
                x.Quantity >= 1)
                .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Quantity, x => x.Quantity - 1)
                .SetProperty(x => x.UpdatedAt, DateTime.Now));

            if (affectedRows == 0)
            {
                throw new Exception(
                    "موجودی کالای مربوط به این تجهیز در انبار تجهیزات کافی نیست.");
            }

            // 5. دریافت اطلاعات کارمند مقصد
            if (!Assignment.ToEmployeeId.HasValue)
            {
                throw new Exception("لطفاً کارمند تحویل‌گیرنده را انتخاب کنید.");
            }

            var employee = await _context.VwEmployees
                .FirstOrDefaultAsync(e => e.Id == Assignment.ToEmployeeId.Value);

            if (employee == null)
            {
                throw new Exception("کارمند انتخاب‌شده پیدا نشد.");
            }
            // 6. دریافت واحد سازمانی واقعی کارمند
            var department = await _context.VwDepartments
                .FirstOrDefaultAsync(d => d.Id == employee.DepartmentId);

            if (department == null)
            {
                throw new Exception("واحد سازمانی کارمند در سیستم پیدا نشد.");
            }

            //// کنترل تطابق واحد انتخاب‌شده با واحد واقعی کارمند
            //if (Assignment.ToDepartmentId.HasValue &&
            //    Assignment.ToDepartmentId.Value != employee.DepartmentId)
            //{
            //    throw new Exception(
            //        "واحد سازمانی انتخاب‌شده با واحد سازمانی کارمند مطابقت ندارد.");
            //}

            //// ثبت واحد واقعی کارمند
            //Assignment.ToDepartmentId = employee.DepartmentId;

            // 7. تکمیل اطلاعات سابقه تحویل
            Assignment.FromEmployeeId = asset.EmployeeId;
            Assignment.FromEmployeeName = asset.EmployeeName;
            Assignment.FromDepartmentId = asset.DepartmentId;
            Assignment.FromDepartmentName = asset.DepartmentName;
            Assignment.FromLocation = asset.Location;

            Assignment.ToEmployeeName = employee.FullName;
            Assignment.ToDepartmentName = department?.Name;

            Assignment.AssignedAt = DateTime.Now;
            Assignment.AssignedBy = User.Identity?.Name;

            Assignment.Reason = "تحویل تجهیز از انبار به کارمند";

            _context.AssetAssignments.Add(Assignment);

          

            // 9. ثبت تراکنش خروج
            var inventoryTransaction = new InventoryTransaction
            {
                WarehouseId = assetWarehouse.Id,
                ProductId = asset.ProductId.Value,
                AssetId = asset.Id,
                Quantity = -1,
                Type = InventoryTransactionType.IssueToEmployee,
                TransactionDate = DateTime.Now,
                Description = $"تحویل تجهیز {asset.Name} به {employee.FullName}",
                CreatedAt = DateTime.Now,
                CreatedBy = User.Identity?.Name ?? "سیستم"
            };

            _context.InventoryTransactions.Add(inventoryTransaction);

            // 10. به‌روزرسانی وضعیت و محل فعلی تجهیز

            var affectedAssets = await _context.Assets
                .Where(a =>
                a.Id == asset.Id &&
                a.Status == AssetStatus.InStorage)
                .ExecuteUpdateAsync(setters => setters
                .SetProperty(a => a.Status, AssetStatus.Assigned)
                .SetProperty(a => a.StatusNote, "تحویل داده شده به کارمند")
                .SetProperty(a => a.EmployeeId, employee.Id)
                .SetProperty(a => a.EmployeeName, employee.FullName)
                .SetProperty(a => a.DepartmentId, Assignment.ToDepartmentId)
                .SetProperty(a => a.DepartmentName, department == null ? null : department.Name)
                .SetProperty(a => a.Location, Assignment.ToLocation)
                .SetProperty(a => a.UpdatedAt, DateTime.Now));

            if (affectedAssets == 0)
            {
                throw new Exception(
                    "این تجهیز قبلاً توسط کاربر دیگری تحویل داده شده است.");
            }

            // 11. ذخیره و تأیید تراکنش
            await _context.SaveChangesAsync();

            await transaction.CommitAsync();

            TempData["Success"] = "تجهیز با موفقیت به کارمند تحویل داده شد.";

            return RedirectToPage("/Assets/Details", new { id = asset.Id });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();

            ModelState.AddModelError("", ex.Message);

            if (Assignment.AssetId > 0)
            {
                Asset = await _context.Assets
                    .FirstOrDefaultAsync(a => a.Id == Assignment.AssetId);
            }

            await LoadSelectListsAsync();

            return Page();
        }
    }

    private async Task LoadSelectListsAsync()
    {
        AssetList = new SelectList(await _context.Assets
         .Include(a => a.Category)
         .Where(a =>
             a.Status == AssetStatus.InStorage &&
             a.Warehouse != null &&
             a.Warehouse.Type == WarehouseType.Asset &&
             a.IsAssembled == false &&
             a.Category.Type == AssetCategoryType.Tagged)
         .OrderBy(a => a.Name)
         .Select(a => new
         {
             a.Id,
             Name = a.Name +
                    (a.PropertyTag != null
                        ? " (" + a.PropertyTag + ")"
                        : "")
         })
         .ToListAsync(),
     "Id",
     "Name");

        EmployeeList = new SelectList(await _context.VwEmployees
        .OrderBy(e => e.FullName)
        .Select(e => new { e.Id, Name = e.FullName + " - " + e.DepartmentName })
        .ToListAsync(), "Id", "Name");

        DepartmentList = new SelectList(await _context.VwDepartments
            .OrderBy(d => d.Name).ToListAsync(), "Id", "Name");
    }
}
