namespace PastFix.Core;

/// <summary>Finds the data folder: an explicit path, or the nearest "data/clients.json" above the app.</summary>
public static class DataFolder
{
    public static string Resolve(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Path.GetFullPath(explicitPath);
            if (!File.Exists(Path.Combine(full, "clients.json")))
            {
                throw new DirectoryNotFoundException($"No clients.json found in data folder '{full}'.");
            }

            return full;
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "data");
                if (File.Exists(Path.Combine(candidate, "clients.json")))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not find the data folder. Set DataPath, for example --DataPath <folder>.");
    }
}
