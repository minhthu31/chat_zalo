using Chat.Application.DTOs.Auth;
using Chat.Application.Interfaces;
using Chat.Application.Services;
using Chat.Api.Filters;
using Chat.Api.Services;
using Chat.Infrastructure.Data;
using System.Security.Cryptography;
using Chat.Infrastructure.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Chat.Api.Controllers;

/// <summary>
/// API phụ trách: POST register, POST provision, POST login, POST logout, POST change-password, GET me, GET csrf.
/// </summary>
[ApiController]
[Route("api/auth")]
[ValidateAntiforgeryJson]
public sealed class AuthController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly IAntiforgery _antiforgery;

    public AuthController(
        IAuthService auth,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        IAntiforgery antiforgery)
    {
        _auth = auth;
        _userManager = userManager;
        _signInManager = signInManager;
        _antiforgery = antiforgery;
    }

    [HttpGet("csrf")]
    [AllowAnonymous]
    public ActionResult<CsrfTokenResponse> GetCsrfToken()
    {
        var tokens = _antiforgery.GetAndStoreTokens(HttpContext);
        Response.Headers.CacheControl = "no-store";
        return Ok(new CsrfTokenResponse
        {
            Token = tokens.RequestToken ?? string.Empty
        });
    }

    [HttpPost("register")]
    [AllowAnonymous]
    public async Task<IActionResult> Register(
        [FromBody] PublicRegistrationRequest request,
        [FromServices] ChatDbContext db,
        [FromServices] IRegistrationMail mail,
        [FromServices] ILogger<AuthController> logger,
        CancellationToken cancellationToken)
    {
        var password = "Aa1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var email = request.Email?.Trim();
            var user = await _auth.RegisterAsync(new RegisterRequest
            {
                Username = request.Username?.Trim(),
                Email = email,
                Password = password
            });

            using var deliveryTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deliveryTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await mail.SendTemporaryPasswordAsync(email!, password, deliveryTimeout.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Registration email delivery failed ({ErrorType}).", ex.GetType().Name);
                return Error(new AuthException("REGISTRATION_EMAIL_FAILED",
                    "Không gửi được mật khẩu tạm. Vui lòng thử đăng ký lại.", 503));
            }

            await transaction.CommitAsync(CancellationToken.None);
            return StatusCode(StatusCodes.Status201Created, user);
        }
        catch (AuthException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("provision")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Provision([FromBody] RegisterRequest? request)
    {
        try
        {
            var user = await _auth.ProvisionAsync(request!);
            return StatusCode(StatusCodes.Status201Created, user);
        }
        catch (AuthException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest? request)
    {
        try
        {
            var user = await _auth.LoginAsync(request!);

            var appUser = await _userManager.FindByIdAsync(user.Id.ToString());
            if (appUser is null)
                return Error(new AuthException("INVALID_CREDENTIALS", "Tên đăng nhập/email hoặc mật khẩu không đúng.", 401));

            await _signInManager.SignInAsync(appUser, isPersistent: false);
            return Ok(user);
        }
        catch (AuthException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        if (User.Identity?.IsAuthenticated != true)
            return Unauthenticated();

        await _auth.LogoutAsync();
        await _signInManager.SignOutAsync();
        return NoContent();
    }

    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest? request)
    {
        if (User.Identity?.IsAuthenticated != true)
            return Unauthenticated();

        var appUser = await _userManager.GetUserAsync(User);
        if (appUser is null)
            return Unauthenticated();

        try
        {
            await _auth.ChangePasswordAsync(appUser.Id, request!);
            await _signInManager.SignOutAsync();
            return NoContent();
        }
        catch (AuthException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        if (User.Identity?.IsAuthenticated != true)
            return Unauthenticated();

        var appUser = await _userManager.GetUserAsync(User);
        if (appUser is null)
            return Unauthenticated();

        return Ok(new UserResponse
        {
            Id = appUser.Id,
            Username = appUser.UserName ?? string.Empty,
            DisplayName = appUser.DisplayName,
            MustChangePassword = appUser.MustChangePassword
        });
    }

    private IActionResult Error(AuthException ex) =>
        StatusCode(ex.StatusCode, new AuthErrorResponse { Code = ex.Code, Message = ex.Message });

    private IActionResult Unauthenticated() =>
        StatusCode(StatusCodes.Status401Unauthorized,
            new AuthErrorResponse { Code = "UNAUTHORIZED", Message = "Bạn chưa đăng nhập." });
}

internal sealed class IdentityAccountGateway : IAccountGateway
{
    private readonly UserManager<ApplicationUser> _users;

    public IdentityAccountGateway(UserManager<ApplicationUser> users)
    {
        _users = users;
    }

    public async Task<AccountCreateResult> CreateAsync(
        string userName,
        string email,
        string password,
        string displayName,
        bool mustChangePassword = false)
    {
        if (await _users.FindByNameAsync(userName) is not null)
            return new AccountCreateResult(AccountCreateStatus.DuplicateUserName);

        if (await _users.FindByEmailAsync(email) is not null)
            return new AccountCreateResult(AccountCreateStatus.DuplicateEmail);

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            Email = email,
            DisplayName = displayName,
            MustChangePassword = mustChangePassword,
            CreatedAt = DateTimeOffset.UtcNow
        };

        IdentityResult result;
        try
        {
            result = await _users.CreateAsync(user, password);
        }
        catch (DbUpdateException)
        {
            if (await _users.FindByNameAsync(userName) is not null)
                return new AccountCreateResult(AccountCreateStatus.DuplicateUserName);
            if (await _users.FindByEmailAsync(email) is not null)
                return new AccountCreateResult(AccountCreateStatus.DuplicateEmail);
            throw;
        }

        if (result.Succeeded)
            return new AccountCreateResult(AccountCreateStatus.Success, ToResponse(user));

        if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateUserName)))
            return new AccountCreateResult(AccountCreateStatus.DuplicateUserName);

        if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateEmail)))
            return new AccountCreateResult(AccountCreateStatus.DuplicateEmail);

        return new AccountCreateResult(
            AccountCreateStatus.InvalidInput,
            Error: string.Join(" ", result.Errors.Select(e => e.Description)));
    }

    public async Task<CredentialResult> VerifyCredentialsAsync(string usernameOrEmail, string password)
    {
        var user = await _users.FindByNameAsync(usernameOrEmail)
                   ?? await _users.FindByEmailAsync(usernameOrEmail);

        if (user is null)
            return new CredentialResult(CredentialStatus.InvalidCredentials);

        if (await _users.IsLockedOutAsync(user))
            return new CredentialResult(CredentialStatus.LockedOut);

        if (!await _users.CheckPasswordAsync(user, password))
        {
            if (_users.SupportsUserLockout)
            {
                await _users.AccessFailedAsync(user);
                if (await _users.IsLockedOutAsync(user))
                    return new CredentialResult(CredentialStatus.LockedOut);
            }

            return new CredentialResult(CredentialStatus.InvalidCredentials);
        }

        if (_users.SupportsUserLockout)
            await _users.ResetAccessFailedCountAsync(user);

        return new CredentialResult(CredentialStatus.Success, ToResponse(user));
    }

    public async Task<ChangePasswordResult> ChangePasswordAsync(
        Guid userId,
        string currentPassword,
        string newPassword)
    {
        var user = await _users.FindByIdAsync(userId.ToString());
        if (user is null)
            return new ChangePasswordResult(
                ChangePasswordStatus.InvalidInput,
                "Không tìm thấy tài khoản.");

        // Identity persists the password hash, security stamp and this flag in one user update.
        var mustChangePassword = user.MustChangePassword;
        user.MustChangePassword = false;
        var result = await _users.ChangePasswordAsync(user, currentPassword, newPassword);
        if (!result.Succeeded)
        {
            user.MustChangePassword = mustChangePassword;
            if (result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.PasswordMismatch)))
                return new ChangePasswordResult(ChangePasswordStatus.InvalidCurrentPassword);

            return new ChangePasswordResult(
                ChangePasswordStatus.InvalidInput,
                string.Join(" ", result.Errors.Select(error => error.Description)));
        }

        return new ChangePasswordResult(ChangePasswordStatus.Success);
    }

    private static UserResponse ToResponse(ApplicationUser user) => new()
    {
        Id = user.Id,
        Username = user.UserName ?? string.Empty,
        DisplayName = user.DisplayName,
        MustChangePassword = user.MustChangePassword
    };
}
