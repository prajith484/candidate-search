using DotNetEnv;

namespace CandidateSearch.Api;

/// <summary>
/// Loads the nearest .env file (walking up from the working directory and the
/// binary directory, which finds the repo-root .env during local development).
/// Existing environment variables are never overwritten.
/// </summary>
public static class EnvFile
{
    public static void Load()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var file = Path.Combine(dir.FullName, ".env");
                if (File.Exists(file))
                {
                    Env.Load(file, new LoadOptions(clobberExistingVars: false));
                    return;
                }
                dir = dir.Parent;
            }
        }
    }
}
