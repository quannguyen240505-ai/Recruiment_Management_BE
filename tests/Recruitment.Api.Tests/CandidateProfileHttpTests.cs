using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

public sealed class CandidateProfileHttpTests
{
    private const string Path = "/api/candidate/profile";
    private static readonly object Valid = new { fullName = "Candidate A", phone = "0901234567", dateOfBirth = "2000-01-01", location = "Quy Nhon", headline = "Developer", summary = "About me" };
    private static async Task<JsonElement> Read(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());

    [Fact]
    public async Task GuestAndRecruiter_CannotAccessProfile()
    {
        using var f = new Factory();
        using var guest = f.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await f.Seed();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsJsonAsync(Path, Valid)).StatusCode);
        using var recruiter = await f.As("r");
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.PutAsJsonAsync(Path, Valid)).StatusCode);
    }

    [Fact]
    public async Task CreateReadUpdate_PersistsAndDoesNotChangeOtherOwner()
    {
        using var f = new Factory();
        using var a = f.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await f.Seed(); await f.Authorize(a, "a");
        using var b = await f.As("b");
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsJsonAsync(Path, Valid)).StatusCode);
        var created = await a.PostAsJsonAsync(Path, Valid);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(Path, created.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync(Path, Valid)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await b.PostAsJsonAsync(Path, new { fullName = "Candidate B" })).StatusCode);
        var update = await a.PutAsJsonAsync(Path, new { fullName = "Updated A", phone = (string?)null, userId = "b", email = "spoof@example.com" });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var actual = await Read(await a.GetAsync(Path));
        Assert.Equal("Updated A", actual.GetProperty("fullName").GetString());
        Assert.Equal("a@example.com", actual.GetProperty("email").GetString());
        Assert.Equal(JsonValueKind.Null, actual.GetProperty("phone").ValueKind);
        Assert.Equal("Candidate B", (await Read(await b.GetAsync(Path))).GetProperty("fullName").GetString());
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, await db.CandidateProfiles.CountAsync());
        Assert.Equal("Updated A", (await db.Users.SingleAsync(u => u.UserId == "a")).FullName);
    }

    [Theory]
    [InlineData("", "0901234567", "2000-01-01")]
    [InlineData("Candidate A", "abc", "2000-01-01")]
    [InlineData("Candidate A", "0901234567", "2999-01-01")]
    public async Task InvalidProfile_DoesNotWrite(string fullName, string phone, string dateOfBirth)
    {
        using var f = new Factory();
        using var a = f.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await f.Seed(); await f.Authorize(a, "a");
        var invalid = new { fullName, phone, dateOfBirth };
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync(Path, invalid)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await a.PostAsJsonAsync(Path, Valid)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync(Path, invalid)).StatusCode);
        Assert.Equal("Candidate A", (await Read(await a.GetAsync(Path))).GetProperty("fullName").GetString());
    }

    [Fact]
    public async Task EducationAndExperience_AreScopedToCurrentOwner()
    {
        using var f = new Factory();
        using var a = f.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await f.Seed(); await f.Authorize(a, "a");
        using var b = await f.As("b");
        Assert.Equal(HttpStatusCode.Created, (await a.PostAsJsonAsync(Path, Valid)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await b.PostAsJsonAsync(Path, new { fullName = "B" })).StatusCode);
        var education = new { schoolName = "University", startDate = "2023-09-01" };
        var experience = new { companyName = "Company", jobTitle = "Intern", startDate = "2025-01-01" };
        var e = await a.PostAsJsonAsync(Path + "/educations", education);
        var x = await a.PostAsJsonAsync(Path + "/experiences", experience);
        Assert.Equal(HttpStatusCode.Created, e.StatusCode);
        Assert.Equal(HttpStatusCode.Created, x.StatusCode);
        var eid = (await Read(e)).GetProperty("educationId").GetInt64();
        var xid = (await Read(x)).GetProperty("experienceId").GetInt64();
        Assert.Equal(HttpStatusCode.NotFound, (await b.PutAsJsonAsync(Path + $"/educations/{eid}", education)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync(Path + $"/experiences/{xid}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync(Path + $"/educations/{eid}", new { schoolName = "University", startDate = "2023-09-01", endDate = "2020-01-01" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.PutAsJsonAsync(Path + $"/educations/{eid}", new { schoolName = "New School", startDate = "2023-09-01" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.PutAsJsonAsync(Path + $"/experiences/{xid}", new { companyName = "Company", jobTitle = "Developer", startDate = "2025-01-01" })).StatusCode);
        // Personal details PUT must preserve child collections.
        Assert.Equal(HttpStatusCode.OK, (await a.PutAsJsonAsync(Path, Valid)).StatusCode);
        var profile = await Read(await a.GetAsync(Path));
        Assert.Equal("New School", profile.GetProperty("educations")[0].GetProperty("schoolName").GetString());
        Assert.Equal("Developer", profile.GetProperty("experiences")[0].GetProperty("jobTitle").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync(Path + $"/educations/{eid}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync(Path + $"/experiences/{xid}")).StatusCode);
        profile = await Read(await a.GetAsync(Path));
        Assert.Equal(0, profile.GetProperty("educations").GetArrayLength());
        Assert.Equal(0, profile.GetProperty("experiences").GetArrayLength());
    }

    [Fact]
    public async Task ReplaceSkills_RejectsInvalidAndAllowsClear()
    {
        using var f = new Factory();
        using var a = f.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await f.Seed(); await f.Authorize(a, "a");
        using var guest = f.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var catalog = await guest.GetAsync("/api/skills?q=Angular");
        Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
        Assert.Equal("angular", (await Read(catalog))[0].GetProperty("skillId").GetString());
        Assert.Equal(HttpStatusCode.Created, (await a.PostAsJsonAsync(Path, Valid)).StatusCode);
        var skills = Path + "/skills";
        Assert.Equal(HttpStatusCode.OK, (await a.PutAsJsonAsync(skills, new { skills = new[] { new { skillId = "angular", proficiency = "Basic" } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync(skills, new { skills = new[] { new { skillId = "missing" } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync(skills, new { skills = new[] { new { skillId = "angular" }, new { skillId = "angular" } } })).StatusCode);
        Assert.Equal(1, (await Read(await a.GetAsync(Path))).GetProperty("skills").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await a.PutAsJsonAsync(skills, new { skills = Array.Empty<object>() })).StatusCode);
        Assert.Equal(0, (await Read(await a.GetAsync(Path))).GetProperty("skills").GetArrayLength());
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:");
        public Factory() => connection.Open();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Jwt:Key", "test-only-candidate-profile-key-0123456789abcdef");
            builder.UseSetting("Jwt:Issuer", "RecruitmentApi");
            builder.UseSetting("Jwt:Audience", "RecruitmentClient");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
                // Also works when SCRUM-157 has subsequently been integrated.
                foreach (var worker in services.Where(s => s.ImplementationType?.Name == "PasswordResetDeliveryWorker").ToList()) services.Remove(worker);
            });
        }
        public async Task Seed()
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            foreach (var (id, role) in new[] { ("a", "CANDIDATE"), ("b", "CANDIDATE"), ("r", "RECRUITER") })
                db.Users.Add(new User { UserId = id, Username = id, Email = id + "@example.com", FullName = id, RoleId = role, AccountStatus = AccountStatus.ACTIVE });
            db.Skills.Add(new Skill { SkillId = "angular", Name = "Angular" });
            await db.SaveChangesAsync();
        }
        public async Task Authorize(HttpClient client, string id)
        {
            using var scope = Services.CreateScope();
            var user = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.SingleAsync(u => u.UserId == id);
            var token = scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        public async Task<HttpClient> As(string id)
        {
            var client = CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            await Authorize(client, id); return client;
        }
        protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) connection.Dispose(); }
    }
}
