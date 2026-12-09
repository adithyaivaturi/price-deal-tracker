using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHostedService<PriceCheckWorker>();
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

const string DataFile = "tracked_products.json";
var httpClient = new HttpClient();
httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

List<TrackedProduct> LoadProducts()
{
    if (!File.Exists(DataFile)) return [];
    var json = File.ReadAllText(DataFile);
    return JsonSerializer.Deserialize<List<TrackedProduct>>(json) ?? [];
}

void SaveProducts(List<TrackedProduct> products)
{
    var json = JsonSerializer.Serialize(products, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(DataFile, json);
}

async Task<decimal?> FetchPriceAsync(string url)
{
    try
    {
        var html = await httpClient.GetStringAsync(url);
        // Match Indian Rupee prices like ₹1,499 or ₹ 1,499.00
        var match = Regex.Match(html, @"₹\s?([0-9,]+(?:\.[0-9]{1,2})?)");
        if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var price))
        {
            return price;
        }
    }
    catch
    {
        // Site may block automated requests or require JS rendering
    }
    return null;
}

async Task SendEmailAlertAsync(string toEmail, TrackedProduct product)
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
    var mail = new MailMessage(smtpUser, toEmail)
    {
        Subject = $"Price Drop Alert: {product.Name} is now ₹{product.CurrentPrice}",
        Body = $"Good news!\n\n{product.Name} has dropped to ₹{product.CurrentPrice} (your target: ₹{product.TargetPrice}).\n\nBuy here: {product.Url}"
    };
    await client.SendMailAsync(mail);
}

app.MapGet("/api/products", () => Results.Ok(LoadProducts()));

app.MapPost("/api/products", async (AddProductRequest req) =>
{
    var products = LoadProducts();
    var currentPrice = await FetchPriceAsync(req.Url);
    var product = new TrackedProduct
    {
        Id = Guid.NewGuid().ToString("N")[..8],
        Name = string.IsNullOrWhiteSpace(req.Name) ? "Tracked Product" : req.Name.Trim(),
        Url = req.Url.Trim(),
        TargetPrice = req.TargetPrice,
        CurrentPrice = currentPrice,
        LastChecked = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
        Status = currentPrice.HasValue && currentPrice <= req.TargetPrice ? "Target Reached!" : "Tracking",
        AlertEmail = req.AlertEmail?.Trim() ?? ""
    };

    products.Add(product);
    SaveProducts(products);

    if (product.Status == "Target Reached!")
    {
        await SendEmailAlertAsync(product.AlertEmail, product);
    }

    return Results.Ok(product);
});

app.MapPost("/api/products/{id}/check", async (string id) =>
{
    var products = LoadProducts();
    var product = products.FirstOrDefault(p => p.Id == id);
    if (product is null) return Results.NotFound();

    var price = await FetchPriceAsync(product.Url);
    if (price.HasValue)
    {
        product.CurrentPrice = price.Value;
        product.Status = price.Value <= product.TargetPrice ? "Target Reached!" : "Tracking";
        if (product.Status == "Target Reached!")
        {
            await SendEmailAlertAsync(product.AlertEmail, product);
        }
    }
    product.LastChecked = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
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

record AddProductRequest(string Name, string Url, decimal TargetPrice, string? AlertEmail);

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
}

class PriceCheckWorker : BackgroundService
{
    private readonly HttpClient _http = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            const string dataFile = "tracked_products.json";
            if (!File.Exists(dataFile)) continue;

            var products = JsonSerializer.Deserialize<List<TrackedProduct>>(File.ReadAllText(dataFile)) ?? [];
            var updated = false;

            foreach (var p in products.Where(x => x.Status != "Target Reached!"))
            {
                try
                {
                    var html = await _http.GetStringAsync(p.Url, stoppingToken);
                    var match = Regex.Match(html, @"₹\s?([0-9,]+(?:\.[0-9]{1,2})?)");
                    if (match.Success && decimal.TryParse(match.Groups[1].Value.Replace(",", ""), out var price))
                    {
                        p.CurrentPrice = price;
                        p.LastChecked = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                        updated = true;

                        if (price <= p.TargetPrice)
                        {
                            p.Status = "Target Reached!";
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
