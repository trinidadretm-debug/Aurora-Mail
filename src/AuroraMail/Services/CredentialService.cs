using Windows.Security.Credentials;

namespace AuroraMail.Services;

/// <summary>
/// Guarda contraseñas y tokens OAuth en el Administrador de credenciales de Windows (PasswordVault).
/// Nunca se escriben en disco en texto plano.
/// </summary>
public static class CredentialService
{
    private static readonly string Resource = "AuroraMail" + Data.AppPaths.Suffix;
    private static readonly PasswordVault Vault = new();

    private static string Key(int accountId, string kind) => $"{accountId}:{kind}";

    public static void Save(int accountId, string kind, string secret)
    {
        Remove(accountId, kind);
        Vault.Add(new PasswordCredential(Resource, Key(accountId, kind), secret));
    }

    public static string? Get(int accountId, string kind)
    {
        try
        {
            var c = Vault.Retrieve(Resource, Key(accountId, kind));
            c.RetrievePassword();
            return c.Password;
        }
        catch { return null; }
    }

    public static void Remove(int accountId, string kind)
    {
        try { Vault.Remove(Vault.Retrieve(Resource, Key(accountId, kind))); } catch { }
    }

    public static void RemoveAll(int accountId)
    {
        foreach (var k in new[] { "password", "smtp-password", "refresh" }) Remove(accountId, k);
    }
}
