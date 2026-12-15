using Microsoft.AspNetCore.DataProtection;

namespace XHealth.Infrastructure.Security;

public sealed class SecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector =
        provider.CreateProtector("XHealth.NotificationChannels.v1");

    public string Protect(string value) => _protector.Protect(value);

    public string Unprotect(string value) => _protector.Unprotect(value);
}
