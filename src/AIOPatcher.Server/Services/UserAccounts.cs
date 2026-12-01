using System.Security.Cryptography;
using System.Text;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>Regeln rund um Benutzerkonten: Einladungen, Rollenwechsel, Schutz des letzten Admins.</summary>
public static class UserAccounts
{
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromHours(24);
    public const int MinPasswordLength = 12;

    public const string AdminPolicy = "Admin";
    public const string OperatorPolicy = "Operator";
    public const string StampClaim = "aiopatcher:stamp";

    public static string HashToken(string token) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())));

    /// <summary>Neue Einladung: setzt Zugangsdaten zurück und liefert den Klartext-Token (nur einmal sichtbar).</summary>
    public static string StartInvite(UserAccount user, DateTime now)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        user.InviteTokenHash = HashToken(token);
        user.InviteExpiresAt = now + InviteLifetime;
        user.PasswordHash = "";
        user.ProtectedTotpSecret = "";
        user.IsSetupComplete = false;
        user.LastTotpTimeStep = 0;
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        RotateStamp(user);
        return token;
    }

    /// <summary>Einladungslink: über die öffentliche Dashboard-Adresse, wenn eingerichtet, sonst intern mit Port.</summary>
    public static string InviteUrl(AIOPatcherOptions options, string token, string? publicDashboardUrl = null) =>
        string.IsNullOrWhiteSpace(publicDashboardUrl)
            ? $"https://{options.UrlHost}:{options.DashboardPort}/invite/{token}"
            : $"{publicDashboardUrl.TrimEnd('/')}/invite/{token}";

    public static async Task<UserAccount?> FindByInviteAsync(AppDbContext db, string token, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = HashToken(token);
        var user = await db.Users.SingleOrDefaultAsync(u => u.InviteTokenHash == hash, ct);
        return user is not null && !user.IsDisabled && user.InviteExpiresAt > now ? user : null;
    }

    public static void RotateStamp(UserAccount user) => user.SecurityStamp = Guid.NewGuid().ToString("N");

    public const int MaxFailedLogins = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Fehlversuch zählen und nach <see cref="MaxFailedLogins"/> sperren, in einer Anweisung in der Datenbank. Gelesen,
    /// erhöht und geschrieben im Speicher zählten gleichzeitige Versuche nur einmal: Wer parallel rät, käme nie an die
    /// Sperre. Rückgabe: dieser Versuch hat die Sperre ausgelöst. Der Benutzer ist danach neu geladen.
    /// </summary>
    public static async Task<bool> RecordFailedLoginAsync(AppDbContext db, UserAccount user, DateTime now, CancellationToken ct)
    {
        DateTime? until = now.Add(LockoutDuration);
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.LockoutUntil, u => u.FailedLoginCount + 1 >= MaxFailedLogins ? until : u.LockoutUntil)
            .SetProperty(u => u.FailedLoginCount, u => u.FailedLoginCount + 1 >= MaxFailedLogins ? 0 : u.FailedLoginCount + 1), ct);
        await db.Entry(user).ReloadAsync(ct);
        return user.LockoutUntil == until;
    }

    /// <summary>
    /// TOTP-Zeitschritt verbrauchen, nur wenn er neuer ist als der zuletzt benutzte (in einer Anweisung): Derselbe Code in
    /// zwei gleichzeitigen Anmeldungen gilt so nur einmal. false = schon benutzt.
    /// </summary>
    public static async Task<bool> TryUseTotpStepAsync(AppDbContext db, UserAccount user, long step, CancellationToken ct)
    {
        var used = await db.Users.Where(u => u.Id == user.Id && u.LastTotpTimeStep < step)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastTotpTimeStep, step), ct) == 1;
        if (used)
        {
            // Stand im Speicher angleichen, ohne ihn erneut zu schreiben
            var property = db.Entry(user).Property(u => u.LastTotpTimeStep);
            property.CurrentValue = step;
            property.OriginalValue = step;
        }

        return used;
    }

    public static bool IsActiveAdmin(UserAccount u) => u.Role == UserRole.Admin && !u.IsDisabled && u.IsSetupComplete;

    /// <summary>
    /// Prüft, ob nach der Änderung noch mindestens ein aktiver Admin übrig bleibt.
    /// Gibt eine Fehlermeldung zurück oder null, wenn die Änderung erlaubt ist.
    /// </summary>
    public static async Task<string?> CheckLastAdminAsync(AppDbContext db, UserAccount target, UserRole newRole, bool newDisabled, bool removesLogin, CancellationToken ct)
    {
        if (!IsActiveAdmin(target))
        {
            return null; // war ohnehin kein aktiver Admin
        }

        var staysActiveAdmin = newRole == UserRole.Admin && !newDisabled && !removesLogin;
        if (staysActiveAdmin)
        {
            return null;
        }

        var otherAdmins = await db.Users.CountAsync(u => u.Id != target.Id && u.Role == UserRole.Admin && !u.IsDisabled && u.IsSetupComplete, ct);
        return otherAdmins == 0 ? L.T("Es muss mindestens ein aktiver Admin bleiben.", "At least one active admin must remain.") : null;
    }

    public static string? ValidateUsername(string? username) =>
        username is null || username.Trim().Length is < 3 or > 64 || username.Trim().Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            ? L.T("Benutzername muss 3 bis 64 Zeichen lang sein, ohne Leerzeichen.", "Username must be 3 to 64 characters long, without spaces.")
            : null;

    public static string? ValidatePassword(string? password) =>
        password is null || password.Length < MinPasswordLength ? L.T($"Passwort muss mindestens {MinPasswordLength} Zeichen lang sein.", $"Password must be at least {MinPasswordLength} characters long.") : null;

    public static string Status(UserAccount u) =>
        u.IsDisabled ? "Disabled" : !u.IsSetupComplete ? (u.InviteExpiresAt > DateTime.UtcNow ? "Invited" : "InviteExpired") : "Active";
}
