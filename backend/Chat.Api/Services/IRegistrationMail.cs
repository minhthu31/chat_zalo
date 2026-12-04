namespace Chat.Api.Services;

public interface IRegistrationMail
{
    Task SendTemporaryPasswordAsync(string email, string username, string password, CancellationToken cancellationToken);
}
