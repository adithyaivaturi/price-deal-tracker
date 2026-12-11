using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHostedService<PriceCheckWorker>();
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

const string ProductsFile = "tracked_products.json";
const string UsersFile = "users.json";

var httpClient = new HttpClient();
httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

string NowIst() => DateTime.UtcNow.AddHours(5).AddMinutes(30).ToString("yyyy-MM-dd HH:mm");

string HashPassword(string password) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));

List<UserAccount> LoadUsers() =>
    File.Exists(UsersFile) ? (JsonSerializer.Deserialize<List<UserAccount>>(File.ReadAllText(UsersFile)) ?? []) : [];

void SaveUsers(List<UserAccount> users) =>
    File.WriteAllText(UsersFile, JsonSerializer.Serialize(users, new JsonSerializerOptions { WriteIndented = true }));

List<TrackedProduct> LoadProducts() =>
    File.Exists(ProductsFile) ? (JsonSerializer.Deserialize<List<TrackedProduct>>(File.ReadAllText(ProductsFile)) ?? []) : [];

void SaveProducts(List<TrackedProduct> products) =>
    File.WriteAllText(ProductsFile, JsonSerializer.Serialize(products, new JsonSerializerOptions { WriteIndented = true }));

async Task<decimal?> FetchPriceAsync(string url, bool allowSheetFallback = true)
{
    try
    {
        var scraperKey = Environment.GetEnvironmentVariable("SCRAPER_API_KEY") ?? "";
        var fetchUrl = string.IsNullOrWhiteSpace(scraperKey)
            ? url
            : $"https://api.scraperapi.com?api_key={scraperKey}&url={Uri.EscapeDataString(url)}";
        var html = await httpClient.GetStringAsync(fetchUrl);
        // 1. Amazon's main price
        var match = Regex.Match(html, @"class=""a-price-whole""[^>]*>([0-9,]+)");
        if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var amzPrice))
            return amzPrice;

        // 2. JSON-LD structured product price (Flipkart, Myntra, etc.)
        match = Regex.Match(html, @"""price""\s*:\s*""?([0-9]+(?:\.[0-9]{1,2})?)""?");
        if (match.Success && decimal.TryParse(match.Groups[1].Value, out var jsonPrice))
            return jsonPrice;

        // 3. Fallback: first ₹ price
        match = Regex.Match(html, @"₹\s?([0-9,]+(?:\.[0-9]{1,2})?)");
        if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var price))
            return price;
    }
    catch { }

    // 4. Fallback: read latest price from Google Sheet Web App (only if no price yet)
    if (!allowSheetFallback) return null;
    try
    {
        var sheetJson = await httpClient.GetStringAsync(
            "https://script.google.com/macros/s/AKfycbxpzFprNKeN3s8B6HFolqL-hFapGadb_2p_GmREy-OB3Z-o4yQLK-P7EXll43GzC3uUEQ/exec");
        using var doc = JsonDocument.Parse(sheetJson);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.TryGetProperty("url", out var u) && u.GetString() == url &&
                row.TryGetProperty("currentPrice", out var cp) && cp.ValueKind == JsonValueKind.Number)
            {
                return cp.GetDecimal();
            }
        }
    }
    catch { }
    return null;
}

async Task SendEmailAsync(string toEmail, string subject, string body)
{
    if (string.IsNullOrWhiteSpace(toEmail)) return;
    var smtpUser = Environment.GetEnvironmentVariable("SMTP_USER") ?? "";
    var smtpPass = Environment.GetEnvironmentVariable("SMTP_PASS") ?? "";
    if (string.IsNullOrWhiteSpace(smtpUser) || string.IsNullOrWhiteSpace(smtpPass)) return;

    var smtpHost = Environment.GetEnvironmentVariable("SMTP_HOST") ?? "smtp.gmail.com";
    var smtpPort = int.TryParse(Environment.GetEnvironmentVariable("SMTP_PORT"), out var p) ? p : 587;

    using var client = new SmtpClient(smtpHost, smtpPort)
    {
        Credentials = new NetworkCredential(smtpUser, smtpPass),
        EnableSsl = true
    };
    await client.SendMailAsync(new MailMessage(smtpUser, toEmail) { Subject = subject, Body = body });
}

// --- Auth Endpoints ---
app.MapPost("/api/auth/register", (AuthRequest req) =>
{
    var users = LoadUsers();
    var email = req.Email.Trim().ToLowerInvariant();
    if (users.Any(u => u.Email == email))
        return Results.BadRequest(new { error = "Email already registered." });

    users.Add(new UserAccount { Email = email, PasswordHash = HashPassword(req.Password) });
    SaveUsers(users);
    return Results.Ok(new { ok = true, email });
});

app.MapPost("/api/auth/login", (AuthRequest req) =>
{
    var users = LoadUsers();
    var email = req.Email.Trim().ToLowerInvariant();
    var user = users.FirstOrDefault(u => u.Email == email && u.PasswordHash == HashPassword(req.Password));
    if (user is null) return Results.Unauthorized();
    return Results.Ok(new { ok = true, email });
});

app.MapPost("/api/auth/forgot-password", async (ForgotRequest req) =>
{
    var users = LoadUsers();
    var email = req.Email.Trim().ToLowerInvariant();
    var user = users.FirstOrDefault(u => u.Email == email);
    if (user is null) return Results.NotFound(new { error = "Email not found." });

    user.ResetCode = Random.Shared.Next(100000, 999999).ToString();
    user.ResetExpiry = DateTime.UtcNow.AddMinutes(15);
    SaveUsers(users);

    await SendEmailAsync(email, "Password Reset Code - Price & Deal Tracker",
        $"Your password reset code is: {user.ResetCode}\n\nIt expires in 15 minutes.");
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/reset-password", (ResetRequest req) =>
{
    var users = LoadUsers();
    var email = req.Email.Trim().ToLowerInvariant();
    var user = users.FirstOrDefault(u => u.Email == email && u.ResetCode == req.Code && u.ResetExpiry > DateTime.UtcNow);
    if (user is null) return Results.BadRequest(new { error = "Invalid or expired reset code." });

    user.PasswordHash = HashPassword(req.NewPassword);
    user.ResetCode = null;
    user.ResetExpiry = null;
    SaveUsers(users);
    return Results.Ok(new { ok = true });
});

// --- Product Endpoints ---
app.MapGet("/api/products", (string? email) =>
{
    var products = LoadProducts();
    if (!string.IsNullOrWhiteSpace(email))
        products = products.Where(p =>
            (string.IsNullOrWhiteSpace(p.OwnerEmail) ? p.AlertEmail : p.OwnerEmail)
            .Equals(email.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
    return Results.Ok(products);
});

app.MapPost("/api/products", (AddProductRequest req) =>
{
    var products = LoadProducts();
    var product = new TrackedProduct
    {
        Id = Guid.NewGuid().ToString("N")[..8],
        Name = string.IsNullOrWhiteSpace(req.Name) ? "Tracked Product" : req.Name.Trim(),
        Url = req.Url.Trim(),
        TargetPrice = req.TargetPrice,
        CurrentPrice = null,
        LastChecked = NowIst(),
        Status = "Tracking",
        AlertEmail = req.AlertEmail?.Trim() ?? "",
        OwnerEmail = req.OwnerEmail?.Trim() ?? ""
    };

    products.Add(product);
    SaveProducts(products);

    _ = Task.Run(async () =>
    {
        var price = await FetchPriceAsync(product.Url, allowSheetFallback: !product.CurrentPrice.HasValue);
        if (price.HasValue)
        {
            var list = LoadProducts();
            var item = list.FirstOrDefault(p => p.Id == product.Id);
            if (item is not null)
            {
                item.CurrentPrice = price.Value;
                item.LastChecked = NowIst();
                if (price.Value <= item.TargetPrice)
                {
                    item.Status = "Alert Sent";
                    await SendEmailAsync(item.AlertEmail,
                        $"Price Drop Alert: {item.Name} is now ₹{item.CurrentPrice}",
                        $"Good news!\n\n{item.Name} dropped to ₹{item.CurrentPrice} (target: ₹{item.TargetPrice}).\n\nLink: {item.Url}");
                }
                SaveProducts(list);
            }
        }
    });

    return Results.Ok(product);
});

app.MapPost("/api/products/{id}/check", async (string id) =>
{
    var products = LoadProducts();
    var product = products.FirstOrDefault(p => p.Id == id);
    if (product is null) return Results.NotFound();

    var price = await FetchPriceAsync(product.Url, allowSheetFallback: !product.CurrentPrice.HasValue);
    if (price.HasValue)
    {
        product.CurrentPrice = price.Value;
        product.Status = price.Value <= product.TargetPrice ? "Alert Sent" : "Tracking";
        if (product.Status == "Alert Sent")
        {
            await SendEmailAsync(product.AlertEmail,
                $"Price Drop Alert: {product.Name} is now ₹{product.CurrentPrice}",
                $"Good news!\n\n{product.Name} dropped to ₹{product.CurrentPrice} (target: ₹{product.TargetPrice}).\n\nLink: {product.Url}");
        }
    }
    product.LastChecked = NowIst();
    SaveProducts(products);
    return Results.Ok(product);
});

app.MapPost("/api/products/{id}/retrack", (string id) =>
{
    var products = LoadProducts();
    var product = products.FirstOrDefault(p => p.Id == id);
    if (product is null) return Results.NotFound();
    product.Status = "Tracking";
    SaveProducts(products);
    return Results.Ok(product);
});

app.MapDelete("/api/products/{id}", (string id) =>
{
    var products = LoadProducts();
    var removed = products.RemoveAll(p => p.Id == id);
    if (removed == 0) return Results.NotFound();
    SaveProducts(products);
    return Results.Ok();
});

app.Run();

record AuthRequest(string Email, string Password);
record ForgotRequest(string Email);
record ResetRequest(string Email, string Code, string NewPassword);
record AddProductRequest(string Name, string Url, decimal TargetPrice, string? AlertEmail, string? OwnerEmail);

class UserAccount
{
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string? ResetCode { get; set; }
    public DateTime? ResetExpiry { get; set; }
}

class TrackedProduct
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public decimal TargetPrice { get; set; }
    public decimal? CurrentPrice { get; set; }
    public string LastChecked { get; set; } = "";
    public string Status { get; set; } = "Tracking";
    public string AlertEmail { get; set; } = "";
    public string OwnerEmail { get; set; } = "";
}

class PriceCheckWorker : BackgroundService
{
    private readonly HttpClient _http = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            const string dataFile = "tracked_products.json";
            if (!File.Exists(dataFile)) continue;

            var products = JsonSerializer.Deserialize<List<TrackedProduct>>(File.ReadAllText(dataFile)) ?? [];
            var updated = false;

            foreach (var p in products.Where(x => x.Status == "Tracking"))
            {
                try
                {
                    var scraperKey = Environment.GetEnvironmentVariable("SCRAPER_API_KEY") ?? "";
                    var fetchUrl = string.IsNullOrWhiteSpace(scraperKey)
                        ? p.Url
                        : $"https://api.scraperapi.com?api_key={scraperKey}&url={Uri.EscapeDataString(p.Url)}";
                    var html = await _http.GetStringAsync(fetchUrl, stoppingToken);
                    var match = Regex.Match(html, @"class=""a-price-whole""[^>]*>([0-9,]+)");
                    if (!match.Success) match = Regex.Match(html, @"₹\s?([0-9,]+(?:\.[0-9]{1,2})?)");

                    if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var price))
                    {
                        p.CurrentPrice = price;
                        p.LastChecked = DateTime.UtcNow.AddHours(5).AddMinutes(30).ToString("yyyy-MM-dd HH:mm");
                        updated = true;

                        if (price <= p.TargetPrice)
                        {
                            p.Status = "Alert Sent";
                            var smtpUser = Environment.GetEnvironmentVariable("SMTP_USER") ?? "";
                            var smtpPass = Environment.GetEnvironmentVariable("SMTP_PASS") ?? "";
                            if (!string.IsNullOrWhiteSpace(p.AlertEmail) && !string.IsNullOrWhiteSpace(smtpUser) && !string.IsNullOrWhiteSpace(smtpPass))
                            {
                                var host = Environment.GetEnvironmentVariable("SMTP_HOST") ?? "smtp.gmail.com";
                                var port = int.TryParse(Environment.GetEnvironmentVariable("SMTP_PORT"), out var pt) ? pt : 587;
                                using var client = new SmtpClient(host, port) { Credentials = new NetworkCredential(smtpUser, smtpPass), EnableSsl = true };
                                await client.SendMailAsync(new MailMessage(smtpUser, p.AlertEmail)
                                {
                                    Subject = $"Price Drop Alert: {p.Name} is now ₹{p.CurrentPrice}",
                                    Body = $"Good news!\n\n{p.Name} dropped to ₹{p.CurrentPrice} (target: ₹{p.TargetPrice}).\n\nLink: {p.Url}"
                                }, stoppingToken);
                            }
                        }
                    }
                }
                catch { }
            }

            if (updated)
            {
                File.WriteAllText(dataFile, JsonSerializer.Serialize(products, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }
}
