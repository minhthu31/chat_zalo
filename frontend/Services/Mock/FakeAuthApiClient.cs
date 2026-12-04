using Chat.Client.Models;

namespace Chat.Client.Services.Mock;

public class FakeAuthApiClient : IAuthApiClient
{
    private record FakeAccount(UserResponse User, string Email, string Password);

    private readonly List<FakeAccount> _accounts = new()
    {
        new(new UserResponse { Id = Guid.NewGuid(), Username = "user01", DisplayName = "Nguyen Van A" },
            "user01@example.com", "Password123!")
    };

    private UserResponse? _current;

    public async Task<UserResponse> RegisterAsync(RegisterRequest request)
    {
        await Task.Delay(500); // giả vờ chờ mạng

        bool trung = _accounts.Any(a =>
            a.User.Username.Equals(request.Username, StringComparison.OrdinalIgnoreCase));

        if (trung)
            throw new ApiException(409, "USERNAME_ALREADY_EXISTS", "Username already exists");

        var user = new UserResponse
        {
            Id = Guid.NewGuid(),
            Username = request.Username,
            DisplayName = request.Username
        };
        _accounts.Add(new FakeAccount(user, request.Email, "Password123!"));
        return user; // theo hợp đồng: đăng ký xong KHÔNG tự đăng nhập
    }

    public async Task<UserResponse> LoginAsync(LoginRequest request)
    {
        await Task.Delay(500);

        var nhap = request.UsernameOrEmail.Trim();
        var acc = _accounts.FirstOrDefault(a => a.User.Username.Equals(nhap, StringComparison.OrdinalIgnoreCase));
        if (acc is null)
        {
            var matches = _accounts.Where(a => a.Email.Equals(nhap, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length == 1)
                acc = matches[0];
        }

        if (acc is null || acc.Password != request.Password)
            throw new ApiException(401, "INVALID_CREDENTIALS", "Invalid username or password");

        _current = acc.User;
        return acc.User;
    }

    public Task LogoutAsync()
    {
        _current = null;
        return Task.CompletedTask;
    }

    public async Task ChangePasswordAsync(ChangePasswordRequest request)
    {
        await Task.Delay(500);

        if (_current is null)
            throw new ApiException(401, "UNAUTHORIZED", "Not logged in");

        var index = _accounts.FindIndex(a => a.User.Id == _current.Id);

        if (_accounts[index].Password != request.CurrentPassword)
            throw new ApiException(400, "INVALID_CURRENT_PASSWORD", "Current password is incorrect");

        _accounts[index] = _accounts[index] with { Password = request.NewPassword };
        _current = null; // giống backend thật: đổi xong phải đăng nhập lại
    }

    public Task<UserResponse?> GetMeAsync() => Task.FromResult(_current);
}
