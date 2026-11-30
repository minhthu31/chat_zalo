using System.Net.Mail;
using Chat.Application.DTOs.Auth;
using Chat.Application.Interfaces;

namespace Chat.Application.Services;

public sealed class AuthService : IAuthService
{
    private const int MaxIdentifierLength = 256;
    private const int MaxUsernameLength = 100;
    private const int MaxEmailLength = 256;
    private const int MaxPasswordLength = 256;

    private readonly IAccountGateway _accounts;

    public AuthService(IAccountGateway accounts)
    {
        _accounts = accounts;
    }

    public async Task<UserResponse> RegisterAsync(RegisterRequest request)
    {
        var errors = ValidateRegister(request);
        if (errors.Count > 0)
            throw AuthException.Validation(string.Join(" ", errors));

        var result = await _accounts.CreateAsync(
            request.Username!,
            request.Email!,
            request.Password!,
            request.Username!,
            mustChangePassword: true);

        return result.Status switch
        {
            AccountCreateStatus.Success when result.User is not null => result.User,
            AccountCreateStatus.DuplicateUserName =>
                throw new AuthException("USERNAME_ALREADY_EXISTS", "Tên đăng nhập đã được sử dụng.", 409),
            AccountCreateStatus.DuplicateEmail =>
                throw new AuthException("EMAIL_ALREADY_EXISTS", "Email đã được sử dụng.", 409),
            AccountCreateStatus.InvalidInput =>
                throw AuthException.Validation(result.Error ?? "Dữ liệu đăng ký không hợp lệ."),
            _ => throw new AuthException("INTERNAL_ERROR", "Không thể tạo tài khoản.", 500)
        };
    }

    public async Task<UserResponse> ProvisionAsync(RegisterRequest request)
    {
        var errors = ValidateRegister(request);
        if (errors.Count > 0)
            throw AuthException.Validation(string.Join(" ", errors));

        var result = await _accounts.CreateAsync(
            request.Username!,
            request.Email!,
            request.Password!,
            request.Username!,
            mustChangePassword: true);

        return result.Status switch
        {
            AccountCreateStatus.Success when result.User is not null => result.User,
            AccountCreateStatus.DuplicateUserName =>
                throw new AuthException("USERNAME_ALREADY_EXISTS", "Tên đăng nhập đã được sử dụng.", 409),
            AccountCreateStatus.DuplicateEmail =>
                throw new AuthException("EMAIL_ALREADY_EXISTS", "Email đã được sử dụng.", 409),
            AccountCreateStatus.InvalidInput =>
                throw AuthException.Validation(result.Error ?? "Dữ liệu tạo tài khoản không hợp lệ."),
            _ => throw new AuthException("INTERNAL_ERROR", "Không thể tạo tài khoản.", 500)
        };
    }

    public async Task<UserResponse> LoginAsync(LoginRequest request)
    {
        if (request is null
            || string.IsNullOrWhiteSpace(request.UsernameOrEmail)
            || string.IsNullOrEmpty(request.Password)
            || request.UsernameOrEmail.Length > MaxIdentifierLength
            || request.Password.Length > MaxPasswordLength)
        {
            throw AuthException.Validation("Vui lòng nhập tên đăng nhập hoặc email và mật khẩu.");
        }

        var result = await _accounts.VerifyCredentialsAsync(request.UsernameOrEmail.Trim(), request.Password);

        return result.Status switch
        {
            CredentialStatus.Success when result.User is not null => result.User,
            CredentialStatus.LockedOut =>
                throw new AuthException("ACCOUNT_LOCKED", "Tài khoản tạm thời bị khóa do đăng nhập sai nhiều lần.", 401),
            _ => throw new AuthException("INVALID_CREDENTIALS", "Tên đăng nhập/email hoặc mật khẩu không đúng.", 401)
        };
    }

    public Task LogoutAsync() => Task.CompletedTask;

    public async Task ChangePasswordAsync(Guid userId, ChangePasswordRequest request)
    {
        var errors = ValidateChangePassword(request);
        if (errors.Count > 0)
            throw AuthException.Validation(string.Join(" ", errors));

        var result = await _accounts.ChangePasswordAsync(
            userId,
            request.CurrentPassword!,
            request.NewPassword!);

        switch (result.Status)
        {
            case ChangePasswordStatus.Success:
                return;

            case ChangePasswordStatus.InvalidCurrentPassword:
                throw new AuthException(
                    "INVALID_CURRENT_PASSWORD",
                    "Mật khẩu hiện tại không đúng.",
                    400);

            case ChangePasswordStatus.InvalidInput:
                throw AuthException.Validation(
                    result.Error ?? "Mật khẩu mới không đáp ứng yêu cầu.");

            default:
                throw new AuthException(
                    "INTERNAL_ERROR",
                    "Không thể đổi mật khẩu.",
                    500);
        }
    }

    private static List<string> ValidateChangePassword(ChangePasswordRequest? request)
    {
        var errors = new List<string>();
        if (request is null)
        {
            errors.Add("Dữ liệu đổi mật khẩu không được để trống.");
            return errors;
        }

        if (string.IsNullOrEmpty(request.CurrentPassword)
            || request.CurrentPassword.Length > MaxPasswordLength)
            errors.Add("Mật khẩu hiện tại không được để trống và không vượt quá 256 ký tự.");

        if (string.IsNullOrEmpty(request.NewPassword)
            || request.NewPassword.Length > MaxPasswordLength)
            errors.Add("Mật khẩu mới không được để trống và không vượt quá 256 ký tự.");

        if (!string.IsNullOrEmpty(request.CurrentPassword)
            && !string.IsNullOrEmpty(request.NewPassword)
            && string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
        {
            errors.Add("Mật khẩu mới không được trùng với mật khẩu hiện tại.");
        }

        return errors;
    }

    private static List<string> ValidateRegister(RegisterRequest? request)
    {
        var errors = new List<string>();
        if (request is null)
        {
            errors.Add("Dữ liệu đăng ký không được để trống.");
            return errors;
        }

        if (string.IsNullOrWhiteSpace(request.Username)
            || request.Username.Length > MaxUsernameLength)
            errors.Add("Tên đăng nhập không được để trống và không vượt quá 100 ký tự.");

        if (!IsValidEmail(request.Email))
            errors.Add("Email không hợp lệ.");

        if (string.IsNullOrEmpty(request.Password) || request.Password.Length > MaxPasswordLength)
            errors.Add("Mật khẩu không được để trống và không vượt quá 256 ký tự.");

        return errors;
    }

    private static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrEmpty(email) || email.Length > MaxEmailLength) return false;
        if (!MailAddress.TryCreate(email, out var parsed)) return false;
        return string.Equals(parsed.Address, email, StringComparison.Ordinal)
               && parsed.Host.Contains(".", StringComparison.Ordinal);
    }
}

public sealed class AuthException : Exception
{
    public string Code { get; }
    public int StatusCode { get; }

    public AuthException(string code, string message, int statusCode) : base(message)
    {
        Code = code;
        StatusCode = statusCode;
    }

    public static AuthException Validation(string message) => new("VALIDATION_ERROR", message, 400);
}

public enum AccountCreateStatus
{
    Success,
    DuplicateUserName,
    DuplicateEmail,
    InvalidInput
}

public sealed record AccountCreateResult(AccountCreateStatus Status, UserResponse? User = null, string? Error = null);

public enum ChangePasswordStatus
{
    Success,
    InvalidCurrentPassword,
    InvalidInput
}

public sealed record ChangePasswordResult(ChangePasswordStatus Status, string? Error = null);

public enum CredentialStatus
{
    Success,
    InvalidCredentials,
    LockedOut
}

public sealed record CredentialResult(CredentialStatus Status, UserResponse? User = null);

public interface IAccountGateway
{
    Task<AccountCreateResult> CreateAsync(string userName, string email, string password, string displayName, bool mustChangePassword = false);

    Task<CredentialResult> VerifyCredentialsAsync(string usernameOrEmail, string password);

    Task<ChangePasswordResult> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword);
}