using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
namespace MonoFlow.Infrastructure;

public sealed class ModelSecretProtector(IDataProtectionProvider provider) : IModelSecretProtector
{
    private IDataProtector For(Guid company) => provider.CreateProtector("MonoFlow.ModelEndpoint.v1", company.ToString("D"));
    public string Protect(Guid company, string secret) => For(company).Protect(secret);
    public string Unprotect(Guid company, string ciphertext) => For(company).Unprotect(ciphertext);
}
