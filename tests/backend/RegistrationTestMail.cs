using System.Collections.Concurrent;
using Chat.Api.Services;

internal sealed class RegistrationTestMail : IRegistrationMail
{
    private static readonly ConcurrentDictionary<string, string> Passwords = new();
    private static readonly ConcurrentDictionary<string, byte> FailedDeliveries = new();

    public static void FailNextDelivery(string email) => FailedDeliveries[email] = 0;

    public Task SendTemporaryPasswordAsync(string email, string username, string password, CancellationToken cancellationToken)
    {
        if (FailedDeliveries.TryRemove(email, out _))
            throw new InvalidOperationException("Simulated registration email failure.");

        Passwords[email] = password;
        return Task.CompletedTask;
    }

    public static string TakePassword(string email) =>
        Passwords.TryRemove(email, out var password)
            ? password
            : throw new InvalidOperationException("No temporary password was delivered.");
}
