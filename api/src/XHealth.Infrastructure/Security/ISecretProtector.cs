namespace XHealth.Infrastructure.Security;

public interface ISecretProtector
{
    string Protect(string value);
    string Unprotect(string value);
}
