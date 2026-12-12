using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHostedService<PriceCheckWorker>();
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

var connString = BuildNpgsqlConnectionString(Environment.GetEnvironmentVariable("DATABASE_URL") ?? "");
await EnsureTablesAsync(connString);

var httpClient = new HttpClient();
httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

string NowIst() => DateTime.UtcNow.AddHours(5).AddMinutes(30).ToString("yyyy-MM-dd HH:mm");

string HashPassword(string password) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));

static string BuildNpgsqlConnectionString(string url)
{
    if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("postgres", StringComparison.OrdinalIgnoreCase))
        return url;
    var uri = new Uri(url);
    var userInfo = uri.UserInfo.Split(':', 2);
    var db = uri.AbsolutePath.TrimStart('/');
    return $"Host={uri.Host};Port={(uri.Port > 0 ? uri.Port : 5432)};Database={db};Username={Uri.UnescapeDataString(userInfo[0])};Password={Uri.UnescapeDataString(userInfo[1])};SSL Mode=Require;Trust Server Certificate=true";
}

static async Task EnsureTablesAsync(string cs)
{
    if (string.IsNullOrWhiteSpace(cs)) return;
    await using var conn = new NpgsqlConnection(cs);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS users (
            email TEXT PRIMARY KEY,
            password_hash TEXT NOT NULL,
            is_verified BOOLEAN DEFAULT FALSE,
            reset_code TEXT,
            reset_expiry TIMESTAMPTZ
        );
        ALTER TABLE users ADD COLUMN IF NOT EXISTS is_verified BOOLEAN DEFAULT FALSE;
        CREATE TABLE IF NOT EXISTS tracked_products (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            url TEXT NOT NULL,
            target_price NUMERIC NOT NULL,
            current_price NUMERIC,
            last_checked TEXT NOT NULL,
            status TEXT NOT NULL,
            alert_email TEXT NOT NULL,
            owner_email TEXT NOT NULL DEFAULT ''
        );
    """;
    await cmd.ExecuteNonQueryAsync();
}

async Task<decimal?> FetchPriceAsync(string url, bool allowSheetFallback = true)
{
    try
    {
        var scraperKey = Environment.GetEnvironmentVariable("SCRAPER_API_KEY") ?? "";
        var fetchUrl = string.IsNullOrWhiteSpace(scraperKey)
            ? url
            : $"https://api.scraperapi.com?api_key={scraperKey}&url={Uri.EscapeDataString(url)}";
        var html = await httpClient.GetStringAsync(fetchUrl);

        var match = Regex.Match(html, @"class=""a-price-whole""[^>]*>([0-9,]+)");
        if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var amzPrice))
            return amzPrice;

        match = Regex.Match(html, @"""price""\s*:\s*""?([0-9]+(?:\.[0-9]{1,2})?)""?");
        if (match.Success && decimal.TryParse(match.Groups[1].Value, out var jsonPrice))
            return jsonPrice;

        match = Regex.Match(html, @"₹\s?([0-9,]+(?:\.[0-9]{1,2})?)");
        if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var price))
            return price;
    }
    catch { }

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

async Task SendSmsAsync(string toPhone, string message)
{
    if (string.IsNullOrWhiteSpace(toPhone)) return;
    var apiKey = Environment.GetEnvironmentVariable("HTTPSMS_API_KEY") ?? "";
    var fromPhone = Environment.GetEnvironmentVariable("HTTPSMS_FROM") ?? "";
    if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(fromPhone)) return;

    var to = toPhone.Trim().StartsWith('+') ? toPhone.Trim() : "+91" + toPhone.Trim();
    using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.httpsms.com/v1/messages/send");
    req.Headers.Add("x-api-key", apiKey);
    req.Content = new StringContent(
        JsonSerializer.Serialize(new { from = fromPhone, to, content = message }),
        Encoding.UTF8, "application/json");
    await httpClient.SendAsync(req);
}

string NormalizePhone(string phone)
{
    var p = phone.Trim().Replace(" ", "").Replace("-", "");
    return p.StartsWith('+') ? p : "+91" + p;
}

// --- Auth Endpoints (Phone + SMS OTP) ---
app.MapPost("/api/auth/register", async (AuthRequest req) =>
{
    var phone = NormalizePhone(req.Phone);
    var otp = Random.Shared.Next(100000, 999999).ToString();
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();

    await using var check = new NpgsqlCommand("SELECT is_verified FROM users WHERE email = @p", conn);
    check.Parameters.AddWithValue("p", phone);
    var existing = await check.ExecuteScalarAsync();
    if (existing is bool verified && verified)
        return Results.BadRequest(new { error = "Phone number already registered." });

    var sql = existing is null
        ? "INSERT INTO users (email, password_hash, is_verified, reset_code, reset_expiry) VALUES (@p, @h, FALSE, @c, @x)"
        : "UPDATE users SET password_hash = @h, is_verified = FALSE, reset_code = @c, reset_expiry = @x WHERE email = @p";
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("p", phone);
    cmd.Parameters.AddWithValue("h", HashPassword(req.Password));
    cmd.Parameters.AddWithValue("c", otp);
    cmd.Parameters.AddWithValue("x", DateTime.UtcNow.AddMinutes(15));
    await cmd.ExecuteNonQueryAsync();

    await SendSmsAsync(phone, $"Your Price & Deal Tracker signup OTP is: {otp}");
    return Results.Ok(new { ok = true, phone });
});

app.MapPost("/api/auth/verify-otp", async (VerifyOtpRequest req) =>
{
    var phone = NormalizePhone(req.Phone);
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        "UPDATE users SET is_verified = TRUE, reset_code = NULL, reset_expiry = NULL WHERE email = @p AND reset_code = @c AND reset_expiry > NOW()", conn);
    cmd.Parameters.AddWithValue("p", phone);
    cmd.Parameters.AddWithValue("c", req.Otp.Trim());
    if (await cmd.ExecuteNonQueryAsync() == 0)
        return Results.BadRequest(new { error = "Invalid or expired OTP." });
    return Results.Ok(new { ok = true, phone });
});

app.MapPost("/api/auth/login", async (AuthRequest req) =>
{
    var phone = NormalizePhone(req.Phone);
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT is_verified FROM users WHERE email = @p AND password_hash = @h", conn);
    cmd.Parameters.AddWithValue("p", phone);
    cmd.Parameters.AddWithValue("h", HashPassword(req.Password));
    var res = await cmd.ExecuteScalarAsync();
    if (res is null) return Results.BadRequest(new { error = "Invalid phone number or password." });
    if (res is bool v && !v) return Results.BadRequest(new { error = "Phone not verified. Please complete OTP signup." });
    return Results.Ok(new { ok = true, phone });
});

app.MapPost("/api/auth/forgot-password", async (ForgotRequest req) =>
{
    var phone = NormalizePhone(req.Phone);
    var otp = Random.Shared.Next(100000, 999999).ToString();
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("UPDATE users SET reset_code = @c, reset_expiry = @x WHERE email = @p AND is_verified = TRUE", conn);
    cmd.Parameters.AddWithValue("c", otp);
    cmd.Parameters.AddWithValue("x", DateTime.UtcNow.AddMinutes(15));
    cmd.Parameters.AddWithValue("p", phone);
    if (await cmd.ExecuteNonQueryAsync() == 0) return Results.NotFound(new { error = "Phone number not registered." });

    await SendSmsAsync(phone, $"Your Price & Deal Tracker password reset OTP is: {otp}");
    return Results.Ok(new { ok = true, phone });
});

app.MapPost("/api/auth/reset-password", async (ResetRequest req) =>
{
    var phone = NormalizePhone(req.Phone);
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        "UPDATE users SET password_hash = @h, reset_code = NULL, reset_expiry = NULL WHERE email = @p AND reset_code = @c AND reset_expiry > NOW()", conn);
    cmd.Parameters.AddWithValue("h", HashPassword(req.NewPassword));
    cmd.Parameters.AddWithValue("p", phone);
    cmd.Parameters.AddWithValue("c", req.Otp.Trim());
    if (await cmd.ExecuteNonQueryAsync() == 0)
        return Results.BadRequest(new { error = "Invalid or expired OTP." });
    return Results.Ok(new { ok = true });
});

// --- Product Endpoints ---
app.MapGet("/api/products", async (string? email) =>
{
    var list = new List<TrackedProduct>();
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    var sql = string.IsNullOrWhiteSpace(email)
        ? "SELECT id, name, url, target_price, current_price, last_checked, status, alert_email, owner_email FROM tracked_products"
        : "SELECT id, name, url, target_price, current_price, last_checked, status, alert_email, owner_email FROM tracked_products WHERE LOWER(COALESCE(NULLIF(owner_email, ''), alert_email)) = LOWER(@e)";
    await using var cmd = new NpgsqlCommand(sql, conn);
    if (!string.IsNullOrWhiteSpace(email)) cmd.Parameters.AddWithValue("e", email.Trim());
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        list.Add(new TrackedProduct
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Url = reader.GetString(2),
            TargetPrice = reader.GetDecimal(3),
            CurrentPrice = reader.IsDBNull(4) ? null : reader.GetDecimal(4),
            LastChecked = reader.GetString(5),
            Status = reader.GetString(6),
            AlertEmail = reader.GetString(7),
            OwnerEmail = reader.GetString(8)
        });
    }
    return Results.Ok(list);
});

app.MapPost("/api/products", async (AddProductRequest req) =>
{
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
        AlertPhone = req.AlertPhone?.Trim() ?? "",
        OwnerEmail = string.IsNullOrWhiteSpace(req.OwnerEmail) ? "" : NormalizePhone(req.OwnerEmail)
    };

    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        "INSERT INTO tracked_products (id, name, url, target_price, current_price, last_checked, status, alert_email, owner_email) VALUES (@id, @n, @u, @tp, NULL, @lc, @s, @ae, @oe)", conn);
    cmd.Parameters.AddWithValue("id", product.Id);
    cmd.Parameters.AddWithValue("n", product.Name);
    cmd.Parameters.AddWithValue("u", product.Url);
    cmd.Parameters.AddWithValue("tp", product.TargetPrice);
    cmd.Parameters.AddWithValue("lc", product.LastChecked);
    cmd.Parameters.AddWithValue("s", product.Status);
    cmd.Parameters.AddWithValue("ae", product.AlertEmail);
    cmd.Parameters.AddWithValue("oe", product.OwnerEmail);
    await cmd.ExecuteNonQueryAsync();

    _ = Task.Run(async () =>
    {
        var price = await FetchPriceAsync(product.Url);
        if (price.HasValue)
        {
            var newStatus = price.Value <= product.TargetPrice ? "Alert Sent" : "Tracking";
            await using var c2 = new NpgsqlConnection(connString);
            await c2.OpenAsync();
            await using var u2 = new NpgsqlCommand(
                "UPDATE tracked_products SET current_price = @cp, last_checked = @lc, status = @s WHERE id = @id", c2);
            u2.Parameters.AddWithValue("cp", price.Value);
            u2.Parameters.AddWithValue("lc", NowIst());
            u2.Parameters.AddWithValue("s", newStatus);
            u2.Parameters.AddWithValue("id", product.Id);
            await u2.ExecuteNonQueryAsync();

            var phone = string.IsNullOrWhiteSpace(product.AlertPhone) ? product.OwnerEmail : product.AlertPhone;
            var unsubUrl = $"https://price-deal-tracker.onrender.com/api/products/{product.Id}/unsubscribe";
            if (newStatus == "Alert Sent")
            {
                await SendSmsAsync(phone, $"Price Drop Alert: {product.Name} is now ₹{price.Value} (target: ₹{product.TargetPrice}).\nBuy: {product.Url}\nStop: {unsubUrl}");
            }
            else
            {
                await SendSmsAsync(phone, $"Tracking Started: {product.Name}!\nCurrent: ₹{price.Value} | Target: ₹{product.TargetPrice}\nWe will SMS you when it drops!\nLink: {product.Url}\nStop: {unsubUrl}");
            }
        }
    });

    return Results.Ok(product);
});

app.MapPost("/api/products/{id}/check", async (string id) =>
{
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var sel = new NpgsqlCommand(
        "SELECT id, name, url, target_price, current_price, last_checked, status, alert_email, owner_email FROM tracked_products WHERE id = @id", conn);
    sel.Parameters.AddWithValue("id", id);
    await using var reader = await sel.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound();

    var product = new TrackedProduct
    {
        Id = reader.GetString(0),
        Name = reader.GetString(1),
        Url = reader.GetString(2),
        TargetPrice = reader.GetDecimal(3),
        CurrentPrice = reader.IsDBNull(4) ? null : reader.GetDecimal(4),
        LastChecked = reader.GetString(5),
        Status = reader.GetString(6),
        AlertEmail = reader.GetString(7),
        OwnerEmail = reader.GetString(8)
    };
    await reader.CloseAsync();

    var price = await FetchPriceAsync(product.Url, allowSheetFallback: !product.CurrentPrice.HasValue);
    if (price.HasValue)
    {
        product.CurrentPrice = price.Value;
        product.Status = price.Value <= product.TargetPrice ? "Alert Sent" : "Tracking";
        if (product.Status == "Alert Sent")
        {
            var msg = $"Price Drop Alert: {product.Name} is now ₹{product.CurrentPrice} (target: ₹{product.TargetPrice}). {product.Url}";
            await SendEmailAsync(product.AlertEmail, $"Price Drop Alert: {product.Name} is now ₹{product.CurrentPrice}", msg);
            var phone = string.IsNullOrWhiteSpace(product.AlertPhone) ? product.OwnerEmail : product.AlertPhone;
            await SendSmsAsync(phone, msg);
        }
    }
    product.LastChecked = NowIst();

    await using var upd = new NpgsqlCommand(
        "UPDATE tracked_products SET current_price = @cp, last_checked = @lc, status = @s WHERE id = @id", conn);
    upd.Parameters.AddWithValue("cp", (object?)product.CurrentPrice ?? DBNull.Value);
    upd.Parameters.AddWithValue("lc", product.LastChecked);
    upd.Parameters.AddWithValue("s", product.Status);
    upd.Parameters.AddWithValue("id", product.Id);
    await upd.ExecuteNonQueryAsync();

    return Results.Ok(product);
});

app.MapPost("/api/products/{id}/retrack", async (string id) =>
{
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("UPDATE tracked_products SET status = 'Tracking' WHERE id = @id", conn);
    cmd.Parameters.AddWithValue("id", id);
    if (await cmd.ExecuteNonQueryAsync() == 0) return Results.NotFound();
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/products/{id}/unsubscribe", async (string id) =>
{
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("UPDATE tracked_products SET status = 'Unsubscribed' WHERE id = @id", conn);
    cmd.Parameters.AddWithValue("id", id);
    await cmd.ExecuteNonQueryAsync();
    return Results.Content("<h3>You have been unsubscribed from this product alert.</h3>", "text/html");
});

app.MapDelete("/api/products/{id}", async (string id) =>
{
    await using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("DELETE FROM tracked_products WHERE id = @id", conn);
    cmd.Parameters.AddWithValue("id", id);
    if (await cmd.ExecuteNonQueryAsync() == 0) return Results.NotFound();
    return Results.Ok();
});

app.Run();

record AuthRequest(string Phone, string Password);
record VerifyOtpRequest(string Phone, string Otp);
record ForgotRequest(string Phone);
record ResetRequest(string Phone, string Otp, string NewPassword);
record AddProductRequest(string Name, string Url, decimal TargetPrice, string? AlertEmail, string? AlertPhone, string? OwnerEmail);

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
    public string AlertPhone { get; set; } = "";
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
            var rawUrl = Environment.GetEnvironmentVariable("DATABASE_URL") ?? "";
            if (string.IsNullOrWhiteSpace(rawUrl)) continue;

            var uri = new Uri(rawUrl);
            var userInfo = uri.UserInfo.Split(':', 2);
            var cs = $"Host={uri.Host};Port={(uri.Port > 0 ? uri.Port : 5432)};Database={uri.AbsolutePath.TrimStart('/')};Username={Uri.UnescapeDataString(userInfo[0])};Password={Uri.UnescapeDataString(userInfo[1])};SSL Mode=Require;Trust Server Certificate=true";

            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync(stoppingToken);

            var products = new List<TrackedProduct>();
            await using (var sel = new NpgsqlCommand("SELECT id, name, url, target_price, alert_email FROM tracked_products WHERE status = 'Tracking'", conn))
            await using (var reader = await sel.ExecuteReaderAsync(stoppingToken))
            {
                while (await reader.ReadAsync(stoppingToken))
                {
                    products.Add(new TrackedProduct
                    {
                        Id = reader.GetString(0),
                        Name = reader.GetString(1),
                        Url = reader.GetString(2),
                        TargetPrice = reader.GetDecimal(3),
                        AlertEmail = reader.GetString(4)
                    });
                }
            }

            foreach (var p in products)
            {
                try
                {
                    var scraperKey = Environment.GetEnvironmentVariable("SCRAPER_API_KEY") ?? "";
                    var fetchUrl = string.IsNullOrWhiteSpace(scraperKey)
                        ? p.Url
                        : $"https://api.scraperapi.com?api_key={scraperKey}&url={Uri.EscapeDataString(p.Url)}";
                    var html = await _http.GetStringAsync(fetchUrl, stoppingToken);

                    var match = Regex.Match(html, @"class=""a-price-whole""[^>]*>([0-9,]+)");
                    if (!match.Success) match = Regex.Match(html, @"""price""\s*:\s*""?([0-9]+(?:\.[0-9]{1,2})?)""?");
                    if (!match.Success) match = Regex.Match(html, @"₹\s?([0-9,]+(?:\.[0-9]{1,2})?)");

                    if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var price))
                    {
                        var newStatus = price <= p.TargetPrice ? "Alert Sent" : "Tracking";
                        await using var upd = new NpgsqlCommand(
                            "UPDATE tracked_products SET current_price = @cp, last_checked = @lc, status = @s WHERE id = @id", conn);
                        upd.Parameters.AddWithValue("cp", price);
                        upd.Parameters.AddWithValue("lc", DateTime.UtcNow.AddHours(5).AddMinutes(30).ToString("yyyy-MM-dd HH:mm"));
                        upd.Parameters.AddWithValue("s", newStatus);
                        upd.Parameters.AddWithValue("id", p.Id);
                        await upd.ExecuteNonQueryAsync(stoppingToken);

                        if (newStatus == "Alert Sent")
                        {
                            var smtpUser = Environment.GetEnvironmentVariable("SMTP_USER") ?? "";
                            var smtpPass = Environment.GetEnvironmentVariable("SMTP_PASS") ?? "";
                            if (!string.IsNullOrWhiteSpace(p.AlertEmail) && !string.IsNullOrWhiteSpace(smtpUser) && !string.IsNullOrWhiteSpace(smtpPass))
                            {
                                var host = Environment.GetEnvironmentVariable("SMTP_HOST") ?? "smtp.gmail.com";
                                var port = int.TryParse(Environment.GetEnvironmentVariable("SMTP_PORT"), out var pt) ? pt : 587;
                                using var client = new SmtpClient(host, port) { Credentials = new NetworkCredential(smtpUser, smtpPass), EnableSsl = true };
                                await client.SendMailAsync(new MailMessage(smtpUser, p.AlertEmail)
                                {
                                    Subject = $"Price Drop Alert: {p.Name} is now ₹{price}",
                                    Body = $"Good news!\n\n{p.Name} dropped to ₹{price} (target: ₹{p.TargetPrice}).\n\nLink: {p.Url}"
                                }, stoppingToken);
                            }
                        }
                    }
                }
                catch { }
            }
        }
    }
}
