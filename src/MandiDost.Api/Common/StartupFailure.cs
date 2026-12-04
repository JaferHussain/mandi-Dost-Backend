using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace MandiDost.Api.Common;

/// <summary>
/// When the API can't start on the live server, IIS only shows "500.30 – app failed to start".
/// Instead, we start a tiny fallback site that answers every request with 503 and a short report:
/// which setting is missing, or why the database can't be reached. Passwords and keys are never shown.
/// The same report goes to stdout (logs\stdout_*.log when enabled) and to App_Data\startup-error.txt.
/// </summary>
public static partial class StartupFailure
{
    public static bool ShouldHandle(Exception ex) =>
        ex is not HostAbortedException // thrown on purpose by test/EF tooling to stop the host
        && string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Production", StringComparison.OrdinalIgnoreCase);

    public static async Task ServeAsync(string[] args, Exception error)
    {
        var builder = WebApplication.CreateBuilder(args);
        var report = await BuildReportAsync(builder.Configuration, error);

        Console.Error.WriteLine(report);
        try
        {
            var dir = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "startup-error.txt"), report);
        }
        catch { /* no write permission: the page and stdout still show it */ }

        var app = builder.Build();
        app.Run(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.Response.WriteAsync(report);
        });
        await app.RunAsync();
    }

    private static async Task<string> BuildReportAsync(IConfiguration config, Exception error)
    {
        var secrets = new[]
        {
            config["Database:Password"], config["Jwt:SigningKey"], config["Seed:AdminPassword"],
            config["Voice:ApiKey"], config["Sms:ApiKey"], config["WhatsApp:AppSecret"], config["WhatsApp:VerifyToken"],
        }.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 4).ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Mandi Dost API could not start.");
        sb.AppendLine($"Time (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("Error:");
        for (var (e, depth) = (error, 0); e is not null && depth < 4; e = e.InnerException, depth++)
            sb.AppendLine($"  {new string(' ', depth * 2)}{e.GetType().Name}: {Clean(e.Message, secrets)}");

        sb.AppendLine();
        sb.AppendLine("Checks:");
        var cs = config.GetConnectionString("Default");
        var dbPassword = config["Database:Password"];
        if (string.IsNullOrWhiteSpace(cs))
            sb.AppendLine("  [X] ConnectionStrings:Default is missing. Is appsettings.Production.json in the site folder?");
        else
        {
            sb.AppendLine("  [ok] ConnectionStrings:Default is set");
            var passwordSet = !string.IsNullOrWhiteSpace(dbPassword) && !dbPassword.StartsWith("PUT_", StringComparison.Ordinal);
            var csHasPlaceholder = cs.Contains("PUT_DATABASE_PASSWORD_HERE", StringComparison.Ordinal);
            sb.AppendLine(passwordSet || !csHasPlaceholder
                ? "  [ok] Database password is filled in"
                : "  [X] Database password is still PUT_...: set Database__Password in web.config");
            sb.AppendLine($"  {await DatabaseCheckAsync(cs, passwordSet ? dbPassword : null, secrets)}");
        }

        var jwt = config["Jwt:SigningKey"] ?? "";
        sb.AppendLine(jwt.StartsWith("PUT_", StringComparison.Ordinal) ? "  [X] Jwt__SigningKey is still the PUT_... placeholder: put your own random key in web.config"
            : Encoding.UTF8.GetByteCount(jwt) < 32 ? "  [X] Jwt__SigningKey is missing or shorter than 32 characters"
            : "  [ok] Jwt__SigningKey is set");

        sb.AppendLine($"  {MediaFolderCheck(config)}");
        sb.AppendLine($"  [i] Database__MigrateOnStartup = {config["Database:MigrateOnStartup"] ?? "(not set)"}");
        sb.AppendLine();
        sb.AppendLine("Fix the [X] lines (web.config / appsettings.Production.json), then restart the site or touch web.config.");
        return sb.ToString();
    }

    private static async Task<string> DatabaseCheckAsync(string cs, string? password, List<string> secrets)
    {
        try
        {
            var b = new SqlConnectionStringBuilder(cs) { ConnectTimeout = 10 };
            if (password is not null) b.Password = password;
            await using var conn = new SqlConnection(b.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE name IN ('Users','UserBlocks','__EFMigrationsHistory')";
            var tables = (int)(await cmd.ExecuteScalarAsync() ?? 0);
            return tables switch
            {
                3 => $"[ok] Database connection works (server '{b.DataSource}', database '{b.InitialCatalog}'), tables are up to date",
                0 => $"[X] Connected to '{b.InitialCatalog}' but it has no tables: run deploy/mandidost-database.sql once",
                _ => $"[X] Connected to '{b.InitialCatalog}' but tables are missing (e.g. UserBlocks): run deploy/mandidost-database.sql",
            };
        }
        catch (SqlException ex)
        {
            return $"[X] Database connection failed (SQL error {ex.Number}): {Clean(ex.Message, secrets)}";
        }
        catch (Exception ex)
        {
            return $"[X] Database check failed: {ex.GetType().Name}: {Clean(ex.Message, secrets)}";
        }
    }

    private static string MediaFolderCheck(IConfiguration config)
    {
        try
        {
            var configured = config["Media:RootPath"];
            var root = string.IsNullOrWhiteSpace(configured) ? Path.Combine(AppContext.BaseDirectory, "App_Data", "media") : configured;
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return "[ok] Photo folder App_Data\\media can be written";
        }
        catch (Exception ex)
        {
            return $"[X] Photo folder App_Data\\media can't be written ({ex.GetType().Name}): give the site's user Modify permission on App_Data";
        }
    }

    /// <summary>Removes passwords/keys from a message (connection-string style and the configured secret values).</summary>
    private static string Clean(string message, List<string> secrets)
    {
        var s = SecretPairs().Replace(message, m => $"{m.Groups[1].Value}=***");
        foreach (var secret in secrets) s = s.Replace(secret, "***", StringComparison.Ordinal);
        return s.ReplaceLineEndings(" ");
    }

    [GeneratedRegex(@"(password|pwd|key|secret|token)\s*=\s*[^;\s]*", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPairs();
}
