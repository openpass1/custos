using System.Security.Cryptography;
using System.ServiceProcess;
using Microsoft.Data.Sqlite;

// A successful restore can still select Windows API stubs or a SQLite binary for the wrong architecture.
if (Environment.Is64BitProcess || Environment.Version.Major != 6)
    throw new InvalidOperationException("Run the Legacy dependency check with the x86 .NET 6 runtime.");

using var database = new SqliteConnection("Data Source=:memory:");
database.Open();
using var command = database.CreateCommand();
command.CommandText = "SELECT sqlite_version()";
Console.WriteLine($"Legacy SQLite {command.ExecuteScalar()}");

var secret = RandomNumberGenerator.GetBytes(32);
var encrypted = ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser);
if (!secret.AsSpan().SequenceEqual(ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser)))
    throw new InvalidOperationException("Windows credential protection failed.");

using var service = new ServiceController("CustosService");
if (service.Status != ServiceControllerStatus.Running)
    throw new InvalidOperationException("The installed Legacy service is not running.");

await InstalledBackupCheck.RunAsync();
