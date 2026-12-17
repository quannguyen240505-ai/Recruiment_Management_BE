using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

public sealed class AdminCompaniesHttpTests : IDisposable
{
    private const string Path = "/api/admin/companies";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly PauseCompanySave _pause = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public AdminCompaniesHttpTests()
    {
        _connection.Open();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Key", "Company-Management-HTTP-Test-Key-2026");
            builder.UseSetting("Jwt:Issuer", "RecruitmentApi");
            builder.UseSetting("Jwt:Audience", "RecruitmentClient");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection).AddInterceptors(_pause));
                var worker = services.Single(service => service.ImplementationType == typeof(PasswordResetDeliveryWorker));
                services.Remove(worker);
            });
        });

        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Companies.AddRange(
            new Company { CompanyId = "comp-02", Name = "Alpha" },
            new Company { CompanyId = "comp-01", Name = "Alpha", Website = "https://old.example", Address = "Old address", Description = "Old description" },
            new Company { CompanyId = "comp-00", Name = "Beta" });
        db.Users.AddRange(CreateUser("ADMIN"), CreateUser("CANDIDATE"), CreateUser("RECRUITER", "comp-01"));
        db.Categories.Add(new Category { CategoryId = "category", Name = "Category" });
        db.Jobs.Add(new Job
        {
            JobId = "job-01", Title = "Test job", CompanyId = "comp-01", RecruiterId = "recruiter",
            CategoryId = "category", Deadline = DateTime.UtcNow.AddDays(7)
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task ListsDefaultPageWithExactShapeAndStableOrder()
    {
        using var response = await SendAsync(HttpMethod.Get, Path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(4, page.EnumerateObject().Count());
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(10, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
        Assert.Collection(page.GetProperty("items").EnumerateArray(),
            item => AssertCompany(item, "Alpha", "https://old.example", "Old address", "Old description"),
            item => AssertCompany(item, "Alpha", null, null, null, companyId: "comp-02"),
            item => AssertCompany(item, "Beta", null, null, null, companyId: "comp-00"));
    }

    [Theory]
    [InlineData("search=%20lph%20&page=2&pageSize=1", 2, "comp-02")]
    [InlineData("search=unmatched", 0, null)]
    [InlineData("page=2147483647&pageSize=100", 3, null)]
    public async Task AppliesSearchAndPagination(string query, int totalCount, string? companyId)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Path}?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(totalCount, page.GetProperty("totalCount").GetInt32());
        var items = page.GetProperty("items");
        if (companyId is null)
        {
            Assert.Equal(0, items.GetArrayLength());
        }
        else
        {
            Assert.Equal(companyId, Assert.Single(items.EnumerateArray()).GetProperty("companyId").GetString());
        }
    }

    [Fact]
    public async Task UpdatesOnlyAllowedFieldsAndPublicJobReadsPersistedCompany()
    {
        using var before = await SendAsync(HttpMethod.Get, $"{Path}/comp-01");
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        var oldCompany = await before.Content.ReadFromJsonAsync<JsonElement>();
        AssertCompany(oldCompany, "Alpha", "https://old.example", "Old address", "Old description");

        using var update = await SendAsync(HttpMethod.Put, $"{Path}/comp-01", new
        {
            companyId = "comp-00",
            name = "  Updated  ",
            website = "https://new.example",
            address = "New address",
            description = "New description",
            recruiters = Array.Empty<object>(),
            jobs = Array.Empty<object>()
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var updated = await update.Content.ReadFromJsonAsync<JsonElement>();
        AssertCompany(updated, "Updated", "https://new.example", "New address", "New description");

        using var detail = await SendAsync(HttpMethod.Get, $"{Path}/comp-01");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        AssertCompany(await detail.Content.ReadFromJsonAsync<JsonElement>(), "Updated", "https://new.example", "New address", "New description");

        using var publicDetail = await _client.GetAsync("/api/jobs/job-01");
        Assert.Equal(HttpStatusCode.OK, publicDetail.StatusCode);
        var jobDetail = await publicDetail.Content.ReadFromJsonAsync<JsonElement>();
        AssertCompany(jobDetail.GetProperty("company"), "Updated", "https://new.example", "New address", "New description");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var recruiter = await db.Users.SingleAsync(user => user.UserId == "recruiter");
        var job = await db.Jobs.SingleAsync();
        Assert.Equal("comp-01", recruiter.CompanyId);
        Assert.Equal("comp-01", job.CompanyId);
        Assert.Equal("recruiter", job.RecruiterId);
        Assert.Equal(3, await db.Companies.CountAsync());
        Assert.Equal("Beta", (await db.Companies.FindAsync("comp-00"))!.Name);
    }

    [Fact]
    public async Task OmittedOptionalFieldsAreClearedOnPut()
    {
        using var response = await SendAsync(HttpMethod.Put, $"{Path}/comp-01", new { name = "Renamed" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertCompany(await response.Content.ReadFromJsonAsync<JsonElement>(), "Renamed", null, null, null);
    }

    [Fact]
    public async Task LastSaveReplacesAllEditableFieldsWhenUpdatesOverlap()
    {
        var lastSave = SendAsync(HttpMethod.Put, $"{Path}/comp-01", new
        {
            name = "Save last", website = "https://old.example", address = "Old address",
            description = "Old description"
        });
        try
        {
            await _pause.WaitUntilReachedAsync();
            using var first = await SendAsync(HttpMethod.Put, $"{Path}/comp-01", new
            {
                name = "Save first", website = "https://first.example", address = "First address",
                description = "First description"
            });
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }
        finally
        {
            _pause.Release();
        }

        using var last = await lastSave;
        Assert.Equal(HttpStatusCode.OK, last.StatusCode);
        using var detail = await SendAsync(HttpMethod.Get, $"{Path}/comp-01");
        AssertCompany(await detail.Content.ReadFromJsonAsync<JsonElement>(), "Save last",
            "https://old.example", "Old address", "Old description");
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("CANDIDATE", HttpStatusCode.Forbidden)]
    [InlineData("RECRUITER", HttpStatusCode.Forbidden)]
    public async Task EveryEndpointRequiresAdmin(string? role, HttpStatusCode expected)
    {
        using var list = await SendAsync(HttpMethod.Get, Path, role: role);
        using var detail = await SendAsync(HttpMethod.Get, $"{Path}/comp-01", role: role);
        using var update = await SendAsync(HttpMethod.Put, $"{Path}/comp-01", new { name = "Changed" }, role);
        Assert.Equal(expected, list.StatusCode);
        Assert.Equal(expected, detail.StatusCode);
        Assert.Equal(expected, update.StatusCode);
        await AssertOriginalCompanyAsync();
    }

    [Fact]
    public async Task MissingIdReturnsProblemDetails()
    {
        using var detail = await SendAsync(HttpMethod.Get, $"{Path}/missing");
        using var update = await SendAsync(HttpMethod.Put, $"{Path}/missing", new { name = "Changed" });
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, update.StatusCode);
        Assert.Equal("application/problem+json", update.Content.Headers.ContentType?.MediaType);
        await AssertOriginalCompanyAsync();
    }

    [Theory]
    [InlineData("page=0", "Page")]
    [InlineData("pageSize=0", "PageSize")]
    [InlineData("pageSize=101", "PageSize")]
    [InlineData("page=text", "page")]
    [InlineData("search", "Search")]
    public async Task RejectsInvalidQuery(string query, string field)
    {
        if (query == "search") query = $"search={new string('s', 201)}";
        using var response = await SendAsync(HttpMethod.Get, $"{Path}?{query}");
        await AssertValidationErrorAsync(response, field);
    }

    [Theory]
    [InlineData("name", null, 0, "Name")]
    [InlineData("name", "   ", 0, "Name")]
    [InlineData("name", null, 201, "Name")]
    [InlineData("website", "ftp://example.com", 0, "Website")]
    [InlineData("website", "https://example.com/", 2049, "Website")]
    [InlineData("address", null, 501, "Address")]
    [InlineData("description", null, 2001, "Description")]
    public async Task RejectsInvalidBodyWithoutPartialUpdate(string property, string? value, int length, string field)
    {
        var body = new Dictionary<string, string?>
        {
            ["name"] = "Changed", ["website"] = "https://changed.example",
            ["address"] = "Changed", ["description"] = "Changed"
        };
        body[property] = length == 0 ? value : (value ?? string.Empty).PadRight(length, 'x');

        using var response = await SendAsync(HttpMethod.Put, $"{Path}/comp-01", body);
        await AssertValidationErrorAsync(response, field);
        await AssertOriginalCompanyAsync();
    }

    private async Task AssertOriginalCompanyAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Path}/comp-01");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertCompany(await response.Content.ReadFromJsonAsync<JsonElement>(), "Alpha", "https://old.example", "Old address", "Old description");
    }

    private static void AssertCompany(
        JsonElement company, string name, string? website, string? address, string? description,
        string companyId = "comp-01")
    {
        Assert.Equal(5, company.EnumerateObject().Count());
        Assert.Equal(companyId, company.GetProperty("companyId").GetString());
        Assert.Equal(name, company.GetProperty("name").GetString());
        Assert.Equal(website, company.GetProperty("website").GetString());
        Assert.Equal(address, company.GetProperty("address").GetString());
        Assert.Equal(description, company.GetProperty("description").GetString());
    }

    private static async Task AssertValidationErrorAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(problem.GetProperty("errors").EnumerateObject(),
            error => string.Equals(field, error.Name, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? role = "ADMIN")
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (role is not null)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(user => user.RoleId == role);
            var tokens = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.CreateToken(user).AccessToken);
        }

        return await _client.SendAsync(request);
    }

    private static User CreateUser(string role, string? companyId = null) => new()
    {
        UserId = role.ToLowerInvariant(),
        Username = role.ToLowerInvariant(),
        Email = $"{role.ToLowerInvariant()}@qa.invalid",
        FullName = role,
        RoleId = role,
        CompanyId = companyId,
        AccountStatus = AccountStatus.ACTIVE,
        CreatedAtUtc = DateTime.UtcNow
    };

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }

    private sealed class PauseCompanySave : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilReachedAsync() => _reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var pauses = eventData.Context!.ChangeTracker.Entries<Company>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.Name == "Save last");
            if (pauses)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }
}
