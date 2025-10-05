using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProductManagementAPI.Data;
using ProductManagementAPI.Models;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using Serilog;

namespace ProductManagementAPI.Controllers;

[Route("api/[controller]")]
[ApiController]
public class OrdersController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ILogger<OrdersController> _logger;

    public OrdersController(AppDbContext context, ILogger<OrdersController> logger)
    {
        _context = context;
        _logger = logger;
    }

    // GET: api/Orders
    [HttpGet]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<IEnumerable<Order>>> GetOrders()
    {
        _logger.LogInformation("Fetching all orders");
        var orders = await _context.Orders
            .Include(o => o.User)
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .ToListAsync();

        return Ok(orders);
    }

    // GET: api/Orders/5
    [HttpGet("{id}")]
    [Authorize(Policy = "UserOnly")]
    public async Task<ActionResult<Order>> GetOrder(int id)
    {
        var userId = GetCurrentUserId();

        var order = await _context.Orders
            .Include(o => o.User)
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null)
        {
            _logger.LogWarning("Order {OrderId} not found", id);
            return NotFound();
        }

        // Users can only see their own orders, admins can see all
        if (order.UserId != userId && !User.IsInRole("Admin"))
        {
            _logger.LogWarning("User {UserId} attempted to access order {OrderId} without permission", userId, id);
            return Forbid();
        }

        return Ok(order);
    }

    // GET: api/Orders/my-orders
    [HttpGet("my-orders")]
    [Authorize(Policy = "UserOnly")]
    public async Task<ActionResult<IEnumerable<Order>>> GetMyOrders()
    {
        var userId = GetCurrentUserId();

        _logger.LogInformation("Fetching orders for user {UserId}", userId);
        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .Where(o => o.UserId == userId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync();

        return Ok(orders);
    }

    // POST: api/Orders
    [HttpPost]
    [Authorize(Policy = "UserOnly")]
    public async Task<ActionResult<Order>> PostOrder(Order order)
    {
        var userId = GetCurrentUserId();

        try
        {
            _logger.LogInformation("Creating new order for user {UserId}", userId);

            // Set user ID and order date
            order.UserId = userId;
            order.OrderDate = DateTime.UtcNow;
            order.Status = "Pending";

            // Calculate total amount
            decimal totalAmount = 0;
            foreach (var item in order.OrderItems)
            {
                var product = await _context.Products.FindAsync(item.ProductId);
                if (product == null)
                {
                    _logger.LogWarning("Product {ProductId} not found when creating order", item.ProductId);
                    return BadRequest($"Product {item.ProductId} not found");
                }

                if (product.Stock < item.Quantity)
                {
                    _logger.LogWarning("Insufficient stock for product {ProductId}", item.ProductId);
                    return BadRequest($"Insufficient stock for product {product.Name}");
                }

                item.UnitPrice = product.Price;
                totalAmount += item.TotalPrice;

                // Reduce stock
                product.Stock -= item.Quantity;
                _context.Entry(product).State = EntityState.Modified;
            }

            order.TotalAmount = totalAmount;

            _context.Orders.Add(order);
            await _context.SaveChangesAsync();

            _logger.LogInformation("Order {OrderId} created successfully for user {UserId}", order.Id, userId);

            // Load the complete order with related data
            var createdOrder = await _context.Orders
                .Include(o => o.User)
                .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.Product)
                .FirstOrDefaultAsync(o => o.Id == order.Id);

            return CreatedAtAction(nameof(GetOrder), new { id = order.Id }, createdOrder);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating order for user {UserId}", userId);
            return StatusCode(500, "Internal server error");
        }
    }

    // PUT: api/Orders/5/status
    [HttpPut("{id}/status")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> UpdateOrderStatus(int id, [FromBody] string status)
    {
        try
        {
            _logger.LogInformation("Updating status of order {OrderId} to {Status}", id, status);

            var order = await _context.Orders.FindAsync(id);
            if (order == null)
            {
                _logger.LogWarning("Order {OrderId} not found for status update", id);
                return NotFound();
            }

            var validStatuses = new[] { "Pending", "Processing", "Shipped", "Delivered", "Cancelled" };
            if (!validStatuses.Contains(status))
            {
                return BadRequest("Invalid status");
            }

            order.Status = status;
            await _context.SaveChangesAsync();

            _logger.LogInformation("Order {OrderId} status updated to {Status}", id, status);

            return NoContent();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating status for order {OrderId}", id);
            return StatusCode(500, "Internal server error");
        }
    }

    private int GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier);
        if (userIdClaim == null || !int.TryParse(userIdClaim.Value, out int userId))
        {
            throw new UnauthorizedAccessException("Invalid user token");
        }
        return userId;
    }
}