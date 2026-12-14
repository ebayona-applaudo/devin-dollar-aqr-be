using System.Text.Json;

namespace AccessQr.CorporateDirectory.Fake;

public static class DirectorySeed
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ResolvePath(string seedPath) => Path.GetFullPath(seedPath, AppContext.BaseDirectory);

    public static IReadOnlyList<DirectoryUser> Load(string path, DirectoryOptions options)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"Directory seed file '{path}' (Directory:SeedPath) was not found.");

        using var stream = File.OpenRead(path);
        var users = JsonSerializer.Deserialize<DirectoryUser[]>(stream, Json)
            ?? throw new InvalidOperationException($"Directory seed file '{path}' is empty.");
        Validate(path, users, options);
        return users;
    }

    private static void Validate(string path, IReadOnlyList<DirectoryUser> users, DirectoryOptions options)
    {
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < users.Count; index++)
        {
            var user = users[index];
            var entry = $"Directory seed '{path}' entry {index} ({user.Mail ?? user.UserPrincipalName ?? user.Id})";
            if (string.IsNullOrWhiteSpace(user.Id) || string.IsNullOrWhiteSpace(user.DisplayName) ||
                string.IsNullOrWhiteSpace(user.Mail) || string.IsNullOrWhiteSpace(user.UserPrincipalName))
                throw new InvalidOperationException($"{entry} must have id, displayName, mail and userPrincipalName.");
            if (!ids.Add(user.Id))
                throw new InvalidOperationException($"{entry} duplicates id '{user.Id}'.");

            foreach (var email in new[] { user.Mail, user.UserPrincipalName }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!options.IsEmployeeEmail(email) && !options.IsApproverEmail(email))
                    throw new InvalidOperationException(
                        $"{entry} has '{email}', outside Directory:EmployeeDomains and Directory:ApproverDomains.");
                if (!emails.Add(email))
                    throw new InvalidOperationException($"{entry} duplicates mail '{email}'.");
            }
        }
    }
}
