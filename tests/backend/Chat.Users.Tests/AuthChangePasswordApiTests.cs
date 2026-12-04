using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Chat.Infrastructure.Data;
using Chat.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Chat.Users.Tests;

public sealed class AuthChangePasswordApiTests
{
    private const string InitialPassword = "Initial_Pass@2026";
    private const string NewPassword = "Changed_Pass@2026";

    private sealed record CsrfBody(string Token);
    private sealed record ErrorBody(string Code, string Message);
    private sealed record UserBody(Guid Id, string Username, string DisplayName, bool MustChangePassword);

    private static WebApplicationFactory<Program> CreateFactory()
    {
        var connectionString = Environment.GetEnvironmentVariable("CHAT_TEST_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException(
                "Set CHAT_TEST_CONNECTION_STRING to the dedicated chat_zalo_test PostgreSQL database with migrations applied.");

        var parsedConnectionString = new DbConnectionStringBuilder
        {
            ConnectionString = connectionString
        };
        if (!parsedConnectionString.TryGetValue("Database", out var databaseValue) ||
            !string.Equals(Convert.ToString(databaseValue), "chat_zalo_test", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "CHAT_TEST_CONNECTION_STRING must target the dedicated 'chat_zalo_test' database. Refusing to run change-password integration tests against any other database.");
        }

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["ConnectionStrings:ChatDb"] = connectionString
                }));

            builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<Chat.Api.Services.IRegistrationMail, RegistrationTestMail>();
                    services.AddDbContext<ChatDbContext>(options => options.UseNpgsql(connectionString));
                });
        });

        try
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            var actualConnectionString = db.Database.GetDbConnection().ConnectionString;
            var actualBuilder = new DbConnectionStringBuilder
            {
                ConnectionString = actualConnectionString
            };

            if (!actualBuilder.TryGetValue("Database", out var actualDatabase) ||
                !string.Equals(Convert.ToString(actualDatabase), "chat_zalo_test", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The ChatDbContext used by the integration tests is not targeting the exact 'chat_zalo_test' database. Refusing to run change-password integration tests.");
            }

            if (!actualBuilder.TryGetValue("Port", out var actualPort) ||
                !string.Equals(Convert.ToString(actualPort), Convert.ToString(parsedConnectionString["Port"]), StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The ChatDbContext is not using the PostgreSQL port configured by CHAT_TEST_CONNECTION_STRING. Refusing to run change-password integration tests.");
            }
        }
        catch
        {
            factory.Dispose();
            throw;
        }

        return factory;
    }

    private static async Task<ApplicationUser> CreateUserAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
        await db.Database.MigrateAsync();

        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var id = Guid.NewGuid();
        var username = $"change_password_{id:N}";
        var user = new ApplicationUser
        {
            Id = id,
            UserName = username,
            Email = $"{username}@example.test",
            DisplayName = "Change password test",
            CreatedAt = DateTimeOffset.UtcNow
        };

        var result = await users.CreateAsync(user, InitialPassword);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(error => error.Description)));
        return user;
    }

    private static async Task<string> GetCsrfAsync(HttpClient client)
    {
        var token = await client.GetFromJsonAsync<CsrfBody>("/api/auth/csrf");
        Assert.NotNull(token);
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token!.Token);
        return token.Token;
    }

    private static async Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password)
    {
        await GetCsrfAsync(client);
        return await client.PostAsJsonAsync("/api/auth/login", new
        {
            usernameOrEmail = username,
            password
        });
    }

    private static async Task LoginSuccessfullyAsync(HttpClient client, string username, string password)
    {
        using var response = await LoginAsync(client, username, password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ChangePassword_Anonymous_Returns401()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await GetCsrfAsync(client);

        using var response = await client.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = InitialPassword,
            newPassword = NewPassword
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("UNAUTHORIZED", (await response.Content.ReadFromJsonAsync<ErrorBody>())!.Code);
    }

    [Fact]
    public async Task ChangePassword_MissingCsrf_Returns400()
    {
        using var factory = CreateFactory();
        var user = await CreateUserAsync(factory);
        using var client = factory.CreateClient();
        await LoginSuccessfullyAsync(client, user.UserName!, InitialPassword);
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");

        using var response = await client.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = InitialPassword,
            newPassword = NewPassword
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_CSRF_TOKEN", (await response.Content.ReadFromJsonAsync<ErrorBody>())!.Code);
    }

    [Fact]
    public async Task ChangePassword_InvalidCsrf_Returns400()
    {
        using var factory = CreateFactory();
        var user = await CreateUserAsync(factory);
        using var client = factory.CreateClient();
        await LoginSuccessfullyAsync(client, user.UserName!, InitialPassword);
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "not-a-valid-antiforgery-token");

        using var response = await client.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = InitialPassword,
            newPassword = NewPassword
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_CSRF_TOKEN", (await response.Content.ReadFromJsonAsync<ErrorBody>())!.Code);
    }

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_ReturnsStable400Error()
    {
        using var factory = CreateFactory();
        var user = await CreateUserAsync(factory);
        using var client = factory.CreateClient();
        await LoginSuccessfullyAsync(client, user.UserName!, InitialPassword);
        await GetCsrfAsync(client);

        using var response = await client.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = "Wrong_Pass@2026",
            newPassword = NewPassword
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_CURRENT_PASSWORD", (await response.Content.ReadFromJsonAsync<ErrorBody>())!.Code);
    }

    [Fact]
    public async Task ChangePassword_WeakNewPassword_ReturnsValidationError()
    {
        using var factory = CreateFactory();
        var user = await CreateUserAsync(factory);
        using var client = factory.CreateClient();
        await LoginSuccessfullyAsync(client, user.UserName!, InitialPassword);
        await GetCsrfAsync(client);

        using var response = await client.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = InitialPassword,
            newPassword = "weak"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", (await response.Content.ReadFromJsonAsync<ErrorBody>())!.Code);
    }

    [Fact]
    public async Task ChangePassword_Success_SignsOutCurrentSession_RevokesOlderSession_AndNewPasswordWorks()
    {
        using var factory = CreateFactory();
        var user = await CreateUserAsync(factory);
        using var currentDevice = factory.CreateClient();
        using var otherDevice = factory.CreateClient();
        await LoginSuccessfullyAsync(currentDevice, user.UserName!, InitialPassword);
        await LoginSuccessfullyAsync(otherDevice, user.UserName!, InitialPassword);

        Assert.Equal(HttpStatusCode.OK, (await currentDevice.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await otherDevice.GetAsync("/api/auth/me")).StatusCode);

        await GetCsrfAsync(currentDevice);
        using (var changeResponse = await currentDevice.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = InitialPassword,
            newPassword = NewPassword
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, changeResponse.StatusCode);
            Assert.Empty(await changeResponse.Content.ReadAsByteArrayAsync());

            var cookieName = factory.Services
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme).Cookie.Name;
            Assert.True(changeResponse.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders));
            Assert.Contains(setCookieHeaders!, header =>
                header.StartsWith($"{cookieName}=", StringComparison.OrdinalIgnoreCase)
                && header.Contains("expires=", StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await currentDevice.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await otherDevice.GetAsync("/api/auth/me")).StatusCode);

        using var newDevice = factory.CreateClient();
        using (var newPasswordLogin = await LoginAsync(newDevice, user.UserName!, NewPassword))
            Assert.Equal(HttpStatusCode.OK, newPasswordLogin.StatusCode);

        using var oldPasswordDevice = factory.CreateClient();
        using (var oldPasswordLogin = await LoginAsync(oldPasswordDevice, user.UserName!, InitialPassword))
            Assert.Equal(HttpStatusCode.Unauthorized, oldPasswordLogin.StatusCode);
    }

    [Fact]
    public async Task Register_MustChangePassword_BlocksChat_RejectsSamePassword_AndUnlocksAfterChange()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            await db.Database.MigrateAsync();
        }

        var id = Guid.NewGuid();
        var username = $"registered_{id:N}";
        var email = $"{username}@example.test";

        // 1. Gọi ẩn danh /api/auth/provision bị từ chối (chỉ Admin được phép)
        await GetCsrfAsync(client);
        using (var anonProvision = await client.PostAsJsonAsync("/api/auth/provision", new
        {
            username = $"provision_{id:N}",
            email = $"provision_{id:N}@example.test",
            password = InitialPassword
        }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonProvision.StatusCode);
        }

        RegistrationTestMail.FailNextDelivery(email);
        await GetCsrfAsync(client);
        using (var failedDelivery = await client.PostAsJsonAsync("/api/auth/register", new { username, email }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failedDelivery.StatusCode);
            var error = await failedDelivery.Content.ReadFromJsonAsync<ErrorBody>();
            Assert.Equal("REGISTRATION_EMAIL_FAILED", error!.Code);
        }

        // Retrying the same registration must work after the failed delivery rolls back.
        await GetCsrfAsync(client);
        using (var registerResponse = await client.PostAsJsonAsync("/api/auth/register", new
        {
            username,
            email
        }))
        {
            Assert.Equal(HttpStatusCode.Created, registerResponse.StatusCode);
            var created = await registerResponse.Content.ReadFromJsonAsync<UserBody>();
            Assert.NotNull(created);
            Assert.True(created!.MustChangePassword);
        }

        var temporaryPassword = RegistrationTestMail.TakePassword(email);
        Assert.Matches("^(?=.*[A-Z])(?=.*[a-z])(?=.*[0-9])(?=.*[!]).{8,}$", temporaryPassword);

        // 3. Đăng nhập nhận cờ true và bị chặn vào chat (403 PASSWORD_CHANGE_REQUIRED)
        using (var loginResponse = await LoginAsync(client, username, temporaryPassword))
        {
            Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
            var loginBody = await loginResponse.Content.ReadFromJsonAsync<UserBody>();
            Assert.True(loginBody!.MustChangePassword);
        }

        using (var blockedChatResponse = await client.GetAsync("/api/conversations"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, blockedChatResponse.StatusCode);
            var error = await blockedChatResponse.Content.ReadFromJsonAsync<ErrorBody>();
            Assert.Equal("PASSWORD_CHANGE_REQUIRED", error!.Code);
        }

        using (var blockedHub = await client.PostAsync("/hubs/chat/negotiate?negotiateVersion=1", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, blockedHub.StatusCode);
            var error = await blockedHub.Content.ReadFromJsonAsync<ErrorBody>();
            Assert.Equal("PASSWORD_CHANGE_REQUIRED", error!.Code);
        }

        // 4. Nhập lại chính mật khẩu tạm vào cả hai ô -> trả 400 VALIDATION_ERROR và chat vẫn bị chặn
        await GetCsrfAsync(client);
        using (var samePasswordResponse = await client.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = temporaryPassword,
            newPassword = temporaryPassword
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, samePasswordResponse.StatusCode);
            var error = await samePasswordResponse.Content.ReadFromJsonAsync<ErrorBody>();
            Assert.Equal("VALIDATION_ERROR", error!.Code);
        }

        using (var stillMeResponse = await client.GetAsync("/api/auth/me"))
        {
            var stillMeBody = await stillMeResponse.Content.ReadFromJsonAsync<UserBody>();
            Assert.True(stillMeBody!.MustChangePassword);
        }

        using (var stillBlockedChat = await client.GetAsync("/api/conversations"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, stillBlockedChat.StatusCode);
        }

        // 5. Đổi sang mật khẩu mới khác mật khẩu cũ -> đăng nhập lại -> cờ false và vào chat được
        await GetCsrfAsync(client);
        using (var changeSuccess = await client.PostAsJsonAsync("/api/auth/change-password", new
        {
            currentPassword = temporaryPassword,
            newPassword = NewPassword
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, changeSuccess.StatusCode);
        }

        using var reloginClient = factory.CreateClient();
        using (var reloginResponse = await LoginAsync(reloginClient, username, NewPassword))
        {
            Assert.Equal(HttpStatusCode.OK, reloginResponse.StatusCode);
            var reloginBody = await reloginResponse.Content.ReadFromJsonAsync<UserBody>();
            Assert.False(reloginBody!.MustChangePassword);
        }

        using (var allowedChatResponse = await reloginClient.GetAsync("/api/conversations"))
        {
            Assert.Equal(HttpStatusCode.OK, allowedChatResponse.StatusCode);
        }

        using var allowedHub = await reloginClient.PostAsync("/hubs/chat/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.OK, allowedHub.StatusCode);

        using var secondClient = factory.CreateClient();
        var secondUsername = $"second_{id:N}";
        await GetCsrfAsync(secondClient);
        using var secondRegistration = await secondClient.PostAsJsonAsync("/api/auth/register", new
        {
            username = secondUsername,
            email
        });
        Assert.Equal(HttpStatusCode.Created, secondRegistration.StatusCode);
        var secondPassword = RegistrationTestMail.TakePassword(email);
        using var ambiguousLogin = await LoginAsync(secondClient, email, secondPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, ambiguousLogin.StatusCode);
        using var secondLogin = await LoginAsync(secondClient, secondUsername, secondPassword);
        Assert.Equal(HttpStatusCode.OK, secondLogin.StatusCode);
        var secondUser = await secondLogin.Content.ReadFromJsonAsync<UserBody>();
        Assert.Equal(secondUsername, secondUser!.Username);
        Assert.True(secondUser.MustChangePassword);
    }
}
