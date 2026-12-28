using System.Text;
using AIDashboards.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

/// <summary>
/// "AIDashboards.Web.exe reset-password [user name]", for an administrator nobody can let back in. What protects it is
/// the data folder: once installed, Windows opens that only to the service and to administrators of the computer.
/// </summary>
public static class PasswordReset
{
    public const string Command = "reset-password";

    private sealed class Factory(string file) : IDbContextFactory<AppDbContext>
    {
        // ReadWrite, so that a wrong folder is an error and not a new, empty database.
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(
            new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ConnectionString).Options);
    }

    /// <param name="ask">Shows its text and returns what was typed, or null when there is nothing to read.</param>
    /// <returns>The exit code: 0 when the password was changed.</returns>
    public static async Task<int> RunAsync(string[] args, string dataDirectory, Func<string, string?> ask, TextWriter output)
    {
        int Stop(string why)
        {
            output.WriteLine(why);
            output.WriteLine("Nothing was changed.");
            return 1;
        }

        var file = Path.Combine(dataDirectory, "app.db");
        // Also the answer when Windows does not let this person look in the folder.
        if (!File.Exists(file))
            return Stop($"The app's data was not found in {dataDirectory}, or you may not open it. " +
                        "Open PowerShell with \"Run as administrator\" and try again.");
        try
        {
            var factory = new Factory(file);
            AppUser user;
            await using (var db = factory.CreateDbContext())
            {
                if ((await db.Database.GetPendingMigrationsAsync()).Any())
                    return Stop("The app's data is from an older version. Start the app once, then try again.");
                var admins = await db.Users.AsNoTracking().Where(u => u.Role == UserRole.Admin && u.Active)
                    .OrderBy(u => u.UserName).ToListAsync();
                var name = args.Length > 1 && !args[1].StartsWith('-') ? args[1].Trim().ToLowerInvariant() : null;
                var found = name is null ? admins : admins.Where(u => u.UserName == name).ToList();
                if (admins.Count == 0) return Stop("There is no administrator account yet. Open the app to make one.");
                if (found.Count != 1)
                    return Stop((name is null ? "There are several administrators." : $"\"{name}\" is not an administrator.") +
                                $" Add one of these names after {Command}: {string.Join(", ", admins.Select(u => u.UserName))}");
                user = found[0];
            }

            output.WriteLine($"New password for the administrator \"{user.UserName}\". What you type is not shown.");
            var password = ask($"New password (at least {AccountService.MinimumLength} characters): ") ?? "";
            if (password.Length < AccountService.MinimumLength)
                return Stop($"The password needs at least {AccountService.MinimumLength} characters.");
            if (ask("Type it again: ") != password) return Stop("The two passwords are not the same.");

            await new AccountService(factory, new LoginThrottle())
                .SetPasswordAsync(new Me(user.Id, user.UserName, user.Role), user.Id, password, " with the reset-password command");
            output.WriteLine($"Done. Sign in as \"{user.UserName}\" with the new password. Older sign-ins of this account have ended.");
            return 0;
        }
        catch (Exception error) when (error is SqliteException or DbUpdateException or UnauthorizedAccessException)
        {
            return Stop("The app's data could not be changed. Open PowerShell with \"Run as administrator\" and try again. " +
                        $"({error.GetBaseException().Message})");
        }
    }

    /// <summary>Reads a line from the keyboard without showing it.</summary>
    public static string? AskHidden(string text)
    {
        Console.Write(text);
        if (Console.IsInputRedirected)
        {
            var line = Console.ReadLine();
            Console.WriteLine();
            return line;
        }
        var typed = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) typed.Length = Math.Max(0, typed.Length - 1);
            else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
        }
        Console.WriteLine();
        return typed.ToString();
    }
}
