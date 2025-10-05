using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProductManagementAPI.Data;
using ProductManagementAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Serilog;

namespace ProductManagementAPI.Controllers;

[Route("api/[controller]")]
[ApiController]
public class ProductsController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ProductsController> _logger;

    public ProductsController(AppDbContext context, IMemoryCache cache, ILogger<ProductsController> logger)
    {
        _context = context;
        _cache = cache;
        _logger = logger;
    }

    // GET: api/Products
    [HttpGet]
    [AllowAnonymous]
    public async Task<ActionResult<IEnumerable<Product>>> GetProducts(int page = 1, int pageSize = 10, string? search = null, string? category = null)
    {
        var query = _context.Products.Include(p => p.Category).AsQueryable();

        // Search functionality
        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(p => p.Name.Contains(search) || (p.Description != null && p.Description.Contains(search)));
        }

        // Filter by category
        if (!string.IsNullOrEmpty(category))
        {
            query = query.Where(p => p.Category != null && p.Category.Name.Contains(category));
        }

        // Pagination
        var totalItems = await query.CountAsync();
        var products = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        // Add pagination metadata to response headers
        Response.Headers.Append("X-Total-Count", totalItems.ToString());
        Response.Headers.Append("X-Page-Size", pageSize.ToString());
        Response.Headers.Append("X-Current-Page", page.ToString());
        Response.Headers.Append("X-Total-Pages", ((totalItems + pageSize - 1) / pageSize).ToString());

        return Ok(products);
    }

    // GET: api/Products/5
    [HttpGet("{id}")]
    [AllowAnonymous]
    public async Task<ActionResult<Product>> GetProduct(int id)
    {
        var cacheKey = $"product_{id}";

        if (!_cache.TryGetValue(cacheKey, out Product? product))
        {
            _logger.LogInformation("Fetching product {ProductId} from database", id);
            product = await _context.Products
                .Include(p => p.Category)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (product == null)
            {
                _logger.LogWarning("Product {ProductId} not found", id);
                return NotFound();
            }

            var cacheOptions = new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5)
            };

            _cache.Set(cacheKey, product, cacheOptions);
            _logger.LogInformation("Product {ProductId} cached for 5 minutes", id);
        }
        else
        {
            _logger.LogInformation("Returning product {ProductId} from cache", id);
        }

        return Ok(product);
    }

    // GET: api/Products/search?name=laptop
    [HttpGet("search")]
    [AllowAnonymous]
    public async Task<ActionResult<IEnumerable<Product>>> SearchProducts(string name)
    {
        if (string.IsNullOrEmpty(name))
            return BadRequest("Name parameter is required");

        var cacheKey = $"products_search_{name.ToLower()}";

        if (!_cache.TryGetValue(cacheKey, out List<Product>? products))
        {
            _logger.LogInformation("Searching products with name containing: {SearchTerm}", name);
            products = await _context.Products
                .Where(p => p.Name.ToLower().Contains(name.ToLower()))
                .ToListAsync();

            var cacheOptions = new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2)
            };

            _cache.Set(cacheKey, products, cacheOptions);
            _logger.LogInformation("Search results for '{SearchTerm}' cached for 2 minutes", name);
        }
        else
        {
            _logger.LogInformation("Returning search results for '{SearchTerm}' from cache", name);
        }

        return Ok(products);
    }

    // POST: api/Products
    [HttpPost]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<Product>> PostProduct(Product product)
    {
        try
        {
            _logger.LogInformation("Creating new product: {ProductName}", product.Name);

            product.CreatedAt = DateTime.UtcNow;
            product.UpdatedAt = DateTime.UtcNow;

            _context.Products.Add(product);
            await _context.SaveChangesAsync();

            // Invalidate cache
            _cache.Remove("products_list");

            _logger.LogInformation("Product {ProductName} created with ID {ProductId}", product.Name, product.Id);

            return CreatedAtAction(nameof(GetProduct), new { id = product.Id }, product);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating product: {ProductName}", product.Name);
            return StatusCode(500, "Internal server error");
        }
    }

    // PUT: api/Products/5
    [HttpPut("{id}")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> PutProduct(int id, Product productDto)
    {
        var existingProduct = await _context.Products.FindAsync(id);
        if (existingProduct == null)
        {
            _logger.LogWarning("Product {ProductId} not found during update", id);
            return NotFound();
        }

        if (id != productDto.Id)
        {
            _logger.LogWarning("Product ID mismatch: {RouteId} vs {ProductId}", id, productDto.Id);
            return BadRequest("Product ID mismatch");
        }

        try
        {
            _logger.LogInformation("Updating product {ProductId}: {ProductName}", id, productDto.Name);

            existingProduct.Name = productDto.Name;
            existingProduct.Price = productDto.Price;
            existingProduct.Stock = productDto.Stock;
            existingProduct.CategoryId = productDto.CategoryId;
            existingProduct.Description = productDto.Description;
            existingProduct.UpdatedAt = DateTime.UtcNow;

            // Only update specific fields
            _context.Entry(existingProduct).State = EntityState.Modified;
            var entry = _context.Entry(existingProduct);
            entry.Property(p => p.Name).IsModified = true;
            entry.Property(p => p.Price).IsModified = true;
            entry.Property(p => p.Stock).IsModified = true;
            entry.Property(p => p.Category).IsModified = true;
            entry.Property(p => p.Description).IsModified = true;
            entry.Property(p => p.UpdatedAt).IsModified = true;

            await _context.SaveChangesAsync();

            // Invalidate cache
            _cache.Remove("products_list");
            _cache.Remove($"product_{id}");

            _logger.LogInformation("Product {ProductId} updated successfully", id);

            return NoContent();
        }
        catch (DbUpdateConcurrencyException ex)
        {
            if (!ProductExists(id))
            {
                _logger.LogWarning("Product {ProductId} not found during update", id);
                return NotFound();
            }
            else
            {
                _logger.LogError(ex, "Concurrency error updating product {ProductId}", id);
                throw;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating product {ProductId}", id);
            return StatusCode(500, "Internal server error");
        }
    }

    // DELETE: api/Products/5
    [HttpDelete("{id}")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> DeleteProduct(int id)
    {
        try
        {
            _logger.LogInformation("Deleting product {ProductId}", id);

            var product = await _context.Products.FindAsync(id);
            if (product == null)
            {
                _logger.LogWarning("Product {ProductId} not found for deletion", id);
                return NotFound();
            }

            _context.Products.Remove(product);
            await _context.SaveChangesAsync();

            // Invalidate cache
            _cache.Remove("products_list");
            _cache.Remove($"product_{id}");

            _logger.LogInformation("Product {ProductId} deleted successfully", id);

            return NoContent();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting product {ProductId}", id);
            return StatusCode(500, "Internal server error");
        }
    }

    private bool ProductExists(int id)
    {
        return _context.Products.Any(e => e.Id == id);
    }
}
