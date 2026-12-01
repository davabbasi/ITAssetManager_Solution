using ITAssetManager.Data;
using ITAssetManager.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace ITAssetManager.Pages.Maintenance;

[Authorize(Policy = "RequireITRole")]
public class IndexModel : PageModel
{
    private readonly ApplicationDbContext _context;
    public IndexModel(ApplicationDbContext context) => _context = context;

    public List<MaintenanceLog> Logs { get; set; } = new();
    public int OpenCount { get; set; }
    public int ResolvedCount { get; set; }
    public decimal TotalCost { get; set; }
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }

    public async Task OnGetAsync()
    {
        var query = BuildQuery();
        Logs = query.ToList();
        OpenCount = Logs.Count(m => !m.IsResolved);
        ResolvedCount = Logs.Count(m => m.IsResolved);
        TotalCost = Logs.Where(m => m.Cost.HasValue).Sum(m => m.Cost!.Value);
    }

    private IQueryable<MaintenanceLog> BuildQuery()
    {
        var query = _context.MaintenanceLogs.Include(m => m.Asset).AsQueryable();
 
        if (!string.IsNullOrEmpty(Search))
        {
            query = query.Where(a =>
                a.Asset.Name.Contains(Search) ||
                (a.Asset.SerialNumber != null && a.Asset.SerialNumber.Contains(Search)) ||
                (a.Asset.Barcode != null && a.Asset.Barcode.Contains(Search)) ||
                (a.Asset.PropertyTag != null && a.Asset.PropertyTag.Contains(Search)) ||
                (a.Asset.Model != null && a.Asset.Model.Contains(Search)));
        }

       

        return query.OrderBy(a => a.Id);
    }
}
