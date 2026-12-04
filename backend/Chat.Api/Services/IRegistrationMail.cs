namespace Chat.Api.Services;

public interface IRegistrationMail
{
    Task SendTemporaryPasswordAsync(string email, string password, CancellationToken cancellationToken);
}
