namespace GFC.Accounting.Services.Security;

/// <summary>
/// Configuration options for GFC.Accounting encryption and key storage.
/// Keys are always stored outside the SQL Server database and git repository.
/// </summary>
public class AccountingSecurityOptions
{
    public const string SectionName = "Accounting:Security";

    /// <summary>
    /// Optional environment variable containing a Base64-encoded 256-bit AES key.
    /// Useful for automated backups/recovery or containerized environments.
    /// </summary>
    public string MasterKeyEnvVar { get; set; } = "GFC_ACCOUNTING_MASTER_KEY";

    /// <summary>
    /// File path where the DPAPI-protected 256-bit master key is stored on Windows IIS.
    /// Kept outside both the database and the web root.
    /// </summary>
    public string MasterKeyFilePath { get; set; } = @"C:\ProgramData\GFC\Accounting\master.key.dpapi";

    /// <summary>
    /// When true (default), auto-generates and DPAPI-protects a new master key file
    /// on first run if neither the env var nor the key file exists.
    /// </summary>
    public bool AutoCreateKeyIfMissing { get; set; } = true;
}
