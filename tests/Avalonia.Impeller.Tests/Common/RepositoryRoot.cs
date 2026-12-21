namespace DashStudio.Tests;

/// <summary>Finds the public repository root by the marker solution file.</summary>
internal static class RepositoryRoot
{
    public static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !File.Exists(System.IO.Path.Combine(dir.FullName, "Avalonia.Impeller.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new DirectoryNotFoundException(
                "Avalonia.Impeller.sln not found above the test binary");
    }

    public static string Path(string relative) =>
        System.IO.Path.Combine(Root(), relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public static string Find(string relative)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8; i++)
        {
            var candidate = System.IO.Path.Combine(
                dir, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
                return candidate;
            dir = System.IO.Path.GetDirectoryName(dir)!;
        }

        throw new FileNotFoundException($"repo-relative file not found: {relative}");
    }
}
